using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SyntaxCapabilityClassifier =
    Calor.Compiler.Migration.FeatureSupport.SyntaxCapabilityClassifier;
using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Effects;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Migration;

/// <summary>
/// Roslyn syntax visitor that builds Calor AST nodes from C# syntax.
/// </summary>
public sealed class RoslynSyntaxVisitor : CSharpSyntaxWalker
{
    private readonly ConversionContext _context;
    private readonly SemanticModel? _semanticModel;
    private readonly CancellationToken _cancellationToken;
    private readonly bool _hasEvaluatedNullableContext;
    internal bool PreserveObliviousDeclarations { get; init; }
    private CSharpParseOptions _parseOptions = new(LanguageVersion.Preview);
    private readonly List<UsingDirectiveNode> _usings = new();
    private readonly List<InterfaceDefinitionNode> _interfaces = new();
    private readonly List<ClassDefinitionNode> _classes = new();
    private readonly List<EnumDefinitionNode> _enums = new();
    private readonly List<DelegateDefinitionNode> _delegates = new();
    private readonly List<FunctionNode> _functions = new();
    private readonly List<StatementNode> _topLevelStatements = new();
    private readonly List<CSharpInteropBlockNode> _moduleInteropBlocks = new();
    private readonly List<CompilerDirectiveNode> _moduleCompilerDirectives = new();
    private readonly List<AstNode> _moduleItems = new();
    private readonly List<NamespaceScopeInfo> _namespaceScopes = new();
    private List<CSharpInteropBlockNode>? _conditionalModuleInteropSink;
    private readonly List<TypePreprocessorBlockNode> _typePreprocessorBlocks = new();
    private bool _insideTypePreprocessorConversion;
    private bool _insideConditionalModuleRecovery;
    private bool _insideMemberPreprocessorRecovery;

    private HashSet<string> _reassignedVariables = new();
    private readonly HashSet<int> _conditionalUsingDirectiveStarts = new();
    private readonly HashSet<int> _conditionalTypeDeclarationStarts = new();
    private readonly List<(int Start, int End)> _conditionalModuleRanges = new();
    private readonly HashSet<int> _conditionalInteropMemberStarts = new();
    private readonly HashSet<int> _conditionalInteropTypeStarts = new();
    private readonly HashSet<int> _conditionalInteropStatementStarts = new();
    private readonly HashSet<int> _compilerDirectiveInteropStatementStarts = new();
    private readonly HashSet<int> _nullableResolutionWarningStarts = new();
    private bool _preserveWholeCompilationUnitForConditionalTopLevel;
    private string? _wholeCompilationUnitFeature;
    private string? _wholeCompilationUnitReason;

    /// <summary>
    /// Accumulates hoisted statements from expression-level chain decomposition.
    /// When ConvertInvocationExpression encounters a chained call that can't be handled by
    /// native operations, it hoists the inner call to a temp bind and adds it here.
    /// ConvertBlock and VisitGlobalStatement flush these before the containing statement.
    /// </summary>
    private readonly List<StatementNode> _pendingStatements = new();
    // The C# lambda each converted block lambda came from, so a temp that cannot be typed escalates it.
    private readonly Dictionary<LambdaExpressionNode, LambdaExpressionSyntax> _blockLambdaSyntax =
        new(ReferenceEqualityComparer.Instance);
    // #1541: the source of each collection node, so an inline use can be preserved verbatim.
    private readonly Dictionary<ExpressionNode, SyntaxNode> _collectionCreationSyntax =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>#943 (D1 RO-DECL-1): `out var x` / `out T x` lowered to a binding before their statement.</summary>
    private readonly HashSet<DeclarationExpressionSyntax> _loweredOutDeclarations = new();
    private int _conditionalRegionDepth;
    private HashSet<ExpressionSyntax>? _evaluatedOperands;

    /// <summary>
    /// Maps variable names to their resolved type names for effect inference.
    /// Populated during conversion using SemanticModel; used by InferEffectsFromCallTarget
    /// to resolve instance method calls (e.g., "client" → "System.Net.Http.HttpClient").
    /// </summary>
    private readonly Dictionary<string, string> _variableTypeMap = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the top-level statements collected during conversion (C# 9+ feature).
    /// </summary>
    public IReadOnlyList<StatementNode> TopLevelStatements => _topLevelStatements;

    public RoslynSyntaxVisitor(
        ConversionContext context,
        SemanticModel? semanticModel = null)
        : this(context, semanticModel, CancellationToken.None)
    {
    }

    public RoslynSyntaxVisitor(
        ConversionContext context,
        SemanticModel? semanticModel,
        CancellationToken cancellationToken)
        : this(
            context,
            semanticModel,
            cancellationToken,
            hasEvaluatedNullableContext: false)
    {
    }

    public RoslynSyntaxVisitor(
        ConversionContext context,
        SemanticModel? semanticModel,
        CancellationToken cancellationToken,
        bool hasEvaluatedNullableContext)
        : base(SyntaxWalkerDepth.Node)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _semanticModel = semanticModel;
        _cancellationToken = cancellationToken;
        _hasEvaluatedNullableContext = hasEvaluatedNullableContext;
    }

    public override void Visit(SyntaxNode? node)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        base.Visit(node);
    }

    /// <summary>
    /// Converts a C# compilation unit to an Calor ModuleNode.
    /// </summary>
    public ModuleNode Convert(CompilationUnitSyntax root, string moduleName)
        => Convert(root, moduleName, null);

    internal ModuleNode Convert(
        CompilationUnitSyntax root, string moduleName, NamespaceDeclarationSyntax? selectedNamespace)
    {
        var moduleAttributes = new AttributeCollection();
        if (PreserveObliviousDeclarations)
            moduleAttributes.Add("nullable", "oblivious");
        var checkOverflow = (_semanticModel?.Compilation.Options as CSharpCompilationOptions)?.CheckOverflow ?? false;
        moduleAttributes.Add("overflow", checkOverflow ? "checked" : "unchecked");
        _cancellationToken.ThrowIfCancellationRequested();
        // Sanitize module name: strip backtick (C# generic arity indicator e.g. MyType`2)
        // and @ prefix to avoid lexer conflicts
        moduleName = moduleName.Replace("`", "").Replace("@", "");
        _usings.Clear();
        _interfaces.Clear();
        _classes.Clear();
        _enums.Clear();
        _delegates.Clear();
        _functions.Clear();
        _topLevelStatements.Clear();
        _moduleInteropBlocks.Clear();
        _moduleCompilerDirectives.Clear();
        _moduleItems.Clear();
        _namespaceScopes.Clear();
        _conditionalModuleInteropSink = null;
        _typePreprocessorBlocks.Clear();
        _conditionalUsingDirectiveStarts.Clear();
        _conditionalTypeDeclarationStarts.Clear();
        _conditionalModuleRanges.Clear();
        _conditionalInteropMemberStarts.Clear();
        _conditionalInteropTypeStarts.Clear();
        _conditionalInteropStatementStarts.Clear();
        _compilerDirectiveInteropStatementStarts.Clear();
        _nullableResolutionWarningStarts.Clear();
        _preserveWholeCompilationUnitForConditionalTopLevel = false;
        _wholeCompilationUnitFeature = null;
        _wholeCompilationUnitReason = null;
        _reassignedVariables = CollectReassignedVariables(root);
        _parseOptions = (CSharpParseOptions)root.SyntaxTree.Options;

        AnalyzeUnsupportedConditionalPlacements(root);
        var allDirectives = root.DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.HasStructure)
            .Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>()
            .ToList();
        if (allDirectives.Any(directive =>
                directive is DefineDirectiveTriviaSyntax
                    or UndefDirectiveTriviaSyntax
                && IsNestedConditionalDirective(
                    directive,
                    allDirectives)))
        {
            _wholeCompilationUnitFeature = "symbol-directive";
            _wholeCompilationUnitReason =
                "Conditional #define/#undef placement is preserved by whole-unit passthrough because it cannot be safely reordered";
        }
        AnalyzeUnsupportedCompilerDirectivePlacements(root);
        if (_parseOptions.Kind == SourceCodeKind.Script)
        {
            _wholeCompilationUnitFeature = "csharp-script";
            _wholeCompilationUnitReason =
                "C# script units, including #r/#load directives, are preserved verbatim until script lowering is modeled";
        }
        else if (root.AttributeLists.Count > 0 || root.Externs.Count > 0)
        {
            _wholeCompilationUnitFeature = root.AttributeLists.Count > 0
                ? "compilation-unit-attribute"
                : "extern-alias";
            _wholeCompilationUnitReason =
                "Compilation-unit attributes and extern aliases are preserved through whole-unit passthrough";
        }
        else if (HasUsingAfterCompilationUnitContent(root))
        {
            _wholeCompilationUnitFeature =
                "compilation-unit-using-ordering";
            _wholeCompilationUnitReason =
                "Compilation unit preserved because a using directive follows a declaration or completed conditional region";
        }
        else if (HasInterleavedTopLevelCompilerDirective(root))
        {
            _wholeCompilationUnitFeature =
                "top-level-directive-ordering";
            _wholeCompilationUnitReason =
                "Compilation unit preserved because compiler directives interleaved with top-level statements cannot be moved into synthetic Main";
        }
        else if (_preserveWholeCompilationUnitForConditionalTopLevel)
        {
            _wholeCompilationUnitFeature =
                "conditional-top-level-statement";
            _wholeCompilationUnitReason =
                "Compilation unit preserved because conditional top-level statements are not structurally modeled";
        }
        else if (UsesUpdatedMemorySafetyRules(root))
        {
            _wholeCompilationUnitFeature = "updated-memory-safety";
            _wholeCompilationUnitReason =
                "Preview memory-safety rules depend on the original lexical safety context";
        }
        if (_wholeCompilationUnitFeature != null)
        {
            // R9: a whole-unit boundary keeps the file as written, every #if branch included,
            // never the text lossy active-branch selection left behind.
            var interop = new CSharpInteropBlockNode(
                GetTextSpan(root),
                _context.TakeWholeUnitPreservationSource(root.ToFullString()),
                _wholeCompilationUnitFeature,
                _wholeCompilationUnitReason,
                InteropMemberKind.Other,
                isCompilationUnitPassthrough: true);
            _context.AssociatePreservation(interop, root);
            _context.RecordUnsupportedFeature(
                _wholeCompilationUnitFeature,
                root.ToFullString(),
                root.GetLocation().GetLineSpan()
                    .StartLinePosition.Line + 1,
                FeatureSupport.GetWorkaround(
                    _wholeCompilationUnitFeature));
            _context.RecordLoss(
                ConversionLossKind.InteropPreserved,
                _wholeCompilationUnitFeature,
                _wholeCompilationUnitReason
                    ?? "Compilation unit preserved verbatim",
                root.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
            return ValidateSourceOverflowPolicy(new ModuleNode(
                GetTextSpan(root),
                "m001",
                "_global",
                [],
                [],
                [],
                [],
                [],
                [],
                [],
                moduleAttributes,
                Array.Empty<IssueNode>(),
                Array.Empty<AssumeNode>(),
                Array.Empty<InvariantNode>(),
                Array.Empty<DecisionNode>(),
                null,
                interopBlocks: [interop],
                items: [interop]), checkOverflow);
        }

        _cancellationToken.ThrowIfCancellationRequested();

        // Recover complete module-level conditional groups before the ordinary
        // Roslyn walk, including disabled branches and nested groups.
        ScanConditionalModuleBlocks(root);
        _cancellationToken.ThrowIfCancellationRequested();

        // Visit all nodes
        if (selectedNamespace == null)
            Visit(root);
        else
        {
            foreach (var directive in root.Usings)
                Visit(directive);
            Visit(selectedNamespace);
        }
        PreserveModuleCompilerDirectives(root);
        NormalizeNamespaceMetadata();
        if (_typePreprocessorBlocks.Count > 0 && _moduleItems.Count == 0)
            RebuildModuleItems();

        // Use a fixed module ID — each file produces exactly one module, and generating
        // the ID after Visit(root) would give inconsistent IDs like m044 due to the
        // shared counter being incremented by inner node conversions.
        var moduleId = "m001";

        // If there are top-level statements (C# 9+ feature), wrap them in a synthetic main function
        var functions = _functions.ToList();
        if (_topLevelStatements.Count > 0)
        {
            var mainFunction = new FunctionNode(
                span: GetTextSpan(root),
                id: "main",
                name: "Main",
                visibility: Visibility.Public,
                parameters: new List<ParameterNode>(),
                output: null, // void return type
                effects: null,
                body: _topLevelStatements,
                attributes: new AttributeCollection());

            functions.Add(mainFunction);
            var namespaceIdentity = GetCurrentNamespaceIdentity();
            var namespaceScopeId = GetCurrentNamespaceScopeId();
            AssociateNamespace(
                mainFunction,
                namespaceIdentity,
                namespaceScopeId,
                $"global::{(string.IsNullOrEmpty(namespaceIdentity) ? "" : namespaceIdentity + ".")}Main");
            if (_moduleItems.Count > 0)
                _moduleItems.Add(mainFunction);
            _context.Stats.MethodsConverted++;
        }

        return ValidateSourceOverflowPolicy(new ModuleNode(
            GetTextSpan(root),
            moduleId,
            moduleName,
            _usings,
            _interfaces,
            _classes,
            _enums,
            Array.Empty<EnumExtensionNode>(),
            _delegates,
            functions,
            moduleAttributes,
            Array.Empty<IssueNode>(),
            Array.Empty<AssumeNode>(),
            Array.Empty<InvariantNode>(),
            Array.Empty<DecisionNode>(),
            null,
            _moduleInteropBlocks.Count > 0 ? _moduleInteropBlocks.ToList() : null,
            refinementTypes: null,
            indexedTypes: null,
            typePreprocessorBlocks: _typePreprocessorBlocks.Count > 0 ? _typePreprocessorBlocks.ToList() : null,
            items: _moduleItems.Count > 0 ? _moduleItems.ToList() : null,
            namespaceScopes: _namespaceScopes.ToList()), checkOverflow);
    }

    private ModuleNode ValidateSourceOverflowPolicy(ModuleNode module, bool checkOverflow)
    {
        if (!checkOverflow || !HasUnscopedInterop(module))
            return module;

        const string reason =
            "Globally checked C# with unscoped opaque interop cannot preserve overflow semantics under ordinary backend settings";
        _context.RecordLoss(ConversionLossKind.Dropped, "checked-compilation-interop", reason, module.Span.Line);
        _context.AddError(reason, "checked-compilation-interop", module.Span.Line);
        return module;

        static bool HasUnscopedInterop(AstNode node)
        {
            if (node is CSharpInteropBlockNode)
                return true;
            if (node is RawCSharpExpressionNode expression)
                return SyntaxFactory.ParseExpression(expression.CSharpCode) is not CheckedExpressionSyntax;
            if (node is RawCSharpNode statement)
                return SyntaxFactory.ParseStatement(statement.CSharpCode) is not CheckedStatementSyntax;
            return Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node).Any(HasUnscopedInterop);
        }
    }

    private void AnalyzeUnsupportedConditionalPlacements(
        CompilationUnitSyntax root)
    {
        var directives = root.DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.GetStructure() is IfDirectiveTriviaSyntax)
            .Select(trivia => (IfDirectiveTriviaSyntax)trivia.GetStructure()!)
            .OrderBy(directive => directive.SpanStart);

        foreach (var directive in directives)
        {
            var ancestors = directive.ParentTrivia.Token.Parent?
                .AncestorsAndSelf()
                .ToList() ?? [];
            if (ancestors.OfType<GlobalStatementSyntax>().Any())
            {
                _preserveWholeCompilationUnitForConditionalTopLevel = true;
                continue;
            }

            var member = ancestors.OfType<MemberDeclarationSyntax>()
                .FirstOrDefault();
            if (member == null)
                continue;
            if (member.AttributeLists.Count > 0)
            {
                var attributeEnd = member.AttributeLists[^1].Span.End;
                var declarationToken = member.ChildTokens()
                    .FirstOrDefault(token =>
                        token.SpanStart >= attributeEnd);
                if (directive.SpanStart >= attributeEnd
                    && declarationToken != default
                    && directive.SpanStart < declarationToken.SpanStart)
                {
                    _wholeCompilationUnitFeature =
                        "conditional-declaration-header";
                    _wholeCompilationUnitReason =
                        "Conditional directive between declaration attributes/modifiers and the declaration is preserved by whole-unit passthrough";
                    continue;
                }
            }
            if (member is TypeDeclarationSyntax headerType
                && directive.SpanStart > headerType.SpanStart
                && directive.SpanStart < headerType.OpenBraceToken.SpanStart)
            {
                _wholeCompilationUnitFeature =
                    "conditional-declaration-header";
                _wholeCompilationUnitReason =
                    "Conditional directive between declaration attributes/modifiers and the declaration is preserved by whole-unit passthrough";
                continue;
            }
            if (member is TypeDeclarationSyntax directType
                && directive.SpanStart > directType.OpenBraceToken.Span.End
                && directive.SpanStart < directType.CloseBraceToken.SpanStart)
            {
                if (!ConditionalBranchesParseCompletely(
                        root,
                        directive,
                        members: true))
                {
                    _conditionalInteropTypeStarts.Add(
                        directType.SpanStart);
                }
                continue;
            }

            if (IsDirectiveInLeadingTrivia(directive, member)
                && member.Parent is CompilationUnitSyntax
                    or BaseNamespaceDeclarationSyntax
                    or TypeDeclarationSyntax)
            {
                continue;
            }

            var nearestBlock = ancestors.OfType<BlockSyntax>().FirstOrDefault();
            if (nearestBlock != null)
            {
                var unsupportedBlockPlacement = ancestors
                    .TakeWhile(node => !ReferenceEquals(node, nearestBlock))
                    .Any(node => node is AnonymousFunctionExpressionSyntax
                        or AccessorDeclarationSyntax
                        or SwitchSectionSyntax
                        or LocalFunctionStatementSyntax);
                unsupportedBlockPlacement |= nearestBlock.Ancestors()
                    .TakeWhile(node => !ReferenceEquals(node, member))
                    .Any(node => node is AnonymousFunctionExpressionSyntax
                        or AccessorDeclarationSyntax
                        or SwitchSectionSyntax
                        or LocalFunctionStatementSyntax);
                if (unsupportedBlockPlacement)
                {
                    _conditionalInteropMemberStarts.Add(member.SpanStart);
                    continue;
                }

                var statement = ancestors.OfType<StatementSyntax>()
                    .FirstOrDefault();
                if (statement != null
                    && IsDirectiveInLeadingTrivia(directive, statement))
                {
                    if (!ConditionalBranchesParseCompletely(
                            root,
                            directive,
                            members: false))
                    {
                        _conditionalInteropMemberStarts.Add(
                            member.SpanStart);
                    }
                    continue;
                }
                if (statement != null)
                {
                    _conditionalInteropStatementStarts.Add(
                        statement.SpanStart);
                    continue;
                }

            }

            if (member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
                _conditionalInteropTypeStarts.Add(member.SpanStart);
            else
                _conditionalInteropMemberStarts.Add(member.SpanStart);
        }
    }

    private static bool ConditionalBranchesParseCompletely(
        CompilationUnitSyntax root,
        IfDirectiveTriviaSyntax opening,
        bool members)
    {
        var source = root.SyntaxTree.GetText();
        var directives = root.DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.HasStructure)
            .Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>()
            .Where(directive => directive is IfDirectiveTriviaSyntax
                or ElifDirectiveTriviaSyntax
                or ElseDirectiveTriviaSyntax
                or EndIfDirectiveTriviaSyntax)
            .Where(directive => directive.SpanStart >= opening.SpanStart)
            .OrderBy(directive => directive.SpanStart)
            .ToList();
        var branches = new List<string>();
        var depth = 0;
        var contentStart = source.Lines
            .GetLineFromPosition(opening.SpanStart)
            .EndIncludingLineBreak;
        foreach (var directive in directives)
        {
            if (directive is IfDirectiveTriviaSyntax)
            {
                depth++;
                continue;
            }
            var line = source.Lines.GetLineFromPosition(
                directive.SpanStart);
            if (depth == 1
                && directive is ElifDirectiveTriviaSyntax
                    or ElseDirectiveTriviaSyntax)
            {
                branches.Add(source.ToString(
                    Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                        contentStart,
                        line.Start)));
                contentStart = line.EndIncludingLineBreak;
                continue;
            }
            if (directive is EndIfDirectiveTriviaSyntax)
            {
                if (depth == 1)
                {
                    branches.Add(source.ToString(
                        Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                            contentStart,
                            line.Start)));
                    break;
                }
                depth--;
            }
        }

        return branches.All(branch =>
        {
            if (string.IsNullOrWhiteSpace(branch))
                return true;
            var wrapper = members
                ? $"class __ConditionalOwner\n{{\n{branch}\n}}"
                : $"class __ConditionalOwner\n{{\nvoid M()\n{{\n{branch}\n}}\n}}";
            var parsed = CSharpSyntaxTree.ParseText(wrapper)
                .GetCompilationUnitRoot();
            if (parsed.GetDiagnostics().Any(diagnostic =>
                    diagnostic.Severity == DiagnosticSeverity.Error))
            {
                return false;
            }
            return members
                ? parsed.DescendantNodes()
                    .OfType<ClassDeclarationSyntax>()
                    .First().Members.Count > 0
                : parsed.DescendantNodes()
                    .OfType<MethodDeclarationSyntax>()
                    .First().Body!.Statements.Count > 0;
        });
    }

    private static bool IsDirectiveInLeadingTrivia(
        DirectiveTriviaSyntax directive,
        MemberDeclarationSyntax member)
        => member.GetLeadingTrivia().Any(trivia =>
            trivia.GetStructure()?.SpanStart == directive.SpanStart);

    private static bool IsDirectiveInLeadingTrivia(
        DirectiveTriviaSyntax directive,
        StatementSyntax statement)
        => statement.GetLeadingTrivia().Any(trivia =>
            trivia.GetStructure()?.SpanStart == directive.SpanStart);

    private static bool HasInterleavedTopLevelCompilerDirective(
        CompilationUnitSyntax root)
    {
        var statements = root.Members
            .OfType<GlobalStatementSyntax>()
            .OrderBy(statement => statement.SpanStart)
            .ToList();
        if (statements.Count == 0)
            return false;
        var firstStatementStart = statements[0].SpanStart;
        return root.DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.HasStructure)
            .Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>()
            .Where(IsPreservedCompilerDirective)
            .Any(directive =>
                directive.SpanStart > firstStatementStart);
    }

    private static bool HasUsingAfterCompilationUnitContent(
        CompilationUnitSyntax root)
    {
        var options = (CSharpParseOptions)root.SyntaxTree.Options;
        var source = root.SyntaxTree.GetText().ToString();
        var conditionSymbols = root
            .DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.HasStructure)
            .Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>()
            .Select(directive => directive switch
            {
                IfDirectiveTriviaSyntax ifDirective =>
                    ifDirective.Condition,
                ElifDirectiveTriviaSyntax elifDirective =>
                    elifDirective.Condition,
                _ => null
            })
            .Where(condition => condition != null)
            .SelectMany(condition => condition!
                .DescendantNodesAndSelf()
                .OfType<IdentifierNameSyntax>())
            .Select(identifier => identifier.Identifier.ValueText)
            .Where(identifier => identifier is not "true" and not "false")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(identifier => identifier, StringComparer.Ordinal)
            .ToList();
        const int exhaustiveSymbolLimit = 8;
        if (conditionSymbols.Count > exhaustiveSymbolLimit)
        {
            return HasPotentialLateUsingLexically(root);
        }

        var fixedSymbols = options.PreprocessorSymbolNames
            .Except(conditionSymbols, StringComparer.Ordinal)
            .ToList();
        var combinations = 1 << conditionSymbols.Count;
        for (var mask = 0; mask < combinations; mask++)
        {
            var symbols = fixedSymbols.Concat(conditionSymbols.Where(
                (_, index) => (mask & (1 << index)) != 0));
            var parsed = CSharpSyntaxTree.ParseText(
                    source,
                    options.WithPreprocessorSymbols(symbols))
                .GetCompilationUnitRoot();
            if (parsed.GetDiagnostics().Any(diagnostic =>
                    diagnostic.Id is "CS1529" or "CS8915"))
            {
                return true;
            }
            if (parsed.Usings.Any(usingDirective =>
                    parsed.Members.Any(member =>
                        member.SpanStart < usingDirective.SpanStart)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasPotentialLateUsingLexically(
        CompilationUnitSyntax root)
    {
        var source = root.SyntaxTree.GetText();
        var options = (CSharpParseOptions)root.SyntaxTree.Options;
        var groups = BuildConditionalModuleSourceTree(root, source);
        var declarationPositions = new List<int>();
        var usingPositions = new List<int>();
        var invalidOrdering = false;

        var outside = source.ToString().ToCharArray();
        foreach (var group in groups)
        {
            for (var index = group.Start;
                 index < group.End && index < outside.Length;
                 index++)
            {
                if (outside[index] is not '\r' and not '\n')
                    outside[index] = ' ';
            }
        }
        CollectText(new string(outside), offset: 0);
        foreach (var group in groups)
            CollectGroup(group);
        return invalidOrdering
            || declarationPositions.Any(declaration =>
                usingPositions.Any(usingPosition =>
                    declaration < usingPosition));

        void CollectGroup(ConditionalModuleSourceGroup group)
        {
            foreach (var branch in group.Branches)
            {
                var text = source.ToString(
                    Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                        branch.ContentStart,
                        branch.ContentEnd));
                CollectText(text, branch.ContentStart);
                foreach (var child in branch.Children)
                    CollectGroup(child);
            }
        }

        void CollectText(string text, int offset)
        {
            var parsed = CSharpSyntaxTree.ParseText(text, options)
                .GetCompilationUnitRoot();
            invalidOrdering |= parsed.GetDiagnostics().Any(diagnostic =>
                diagnostic.Id is "CS1529" or "CS8915");
            declarationPositions.AddRange(parsed.Members.Select(member =>
                offset + member.SpanStart));
            usingPositions.AddRange(parsed.Usings.Select(usingDirective =>
                offset + usingDirective.SpanStart));
        }
    }

    private void AnalyzeUnsupportedCompilerDirectivePlacements(
        CompilationUnitSyntax root)
    {
        foreach (var directive in root
                     .DescendantTrivia(descendIntoTrivia: true)
                     .Where(trivia => trivia.HasStructure)
                     .Select(trivia => trivia.GetStructure())
                     .OfType<DirectiveTriviaSyntax>()
                     .Where(IsPreservedCompilerDirective))
        {
            if (directive is DefineDirectiveTriviaSyntax
                or UndefDirectiveTriviaSyntax)
            {
                continue;
            }
            if (directive is LineDirectiveTriviaSyntax
                or LineSpanDirectiveTriviaSyntax)
            {
                _wholeCompilationUnitFeature = "line-directive";
                _wholeCompilationUnitReason =
                    "Active #line directives require exact compilation-unit position and are preserved by whole-unit passthrough";
                continue;
            }
            if (!directive.IsActive)
                continue;

            var ancestors = directive.ParentTrivia.Token.Parent?
                .AncestorsAndSelf()
                .ToList() ?? [];
            if (GetDirectiveScope(directive) != null)
                continue;

            var owningStatement = ancestors
                .OfType<BlockSyntax>()
                .Select(block => block.Statements.FirstOrDefault(statement =>
                    statement.FullSpan.Contains(directive.SpanStart)))
                .FirstOrDefault(statement => statement != null);
            if (owningStatement != null)
            {
                _compilerDirectiveInteropStatementStarts.Add(
                    owningStatement.SpanStart);
                continue;
            }

            var member = ancestors.OfType<MemberDeclarationSyntax>()
                .FirstOrDefault();
            if (member == null)
                continue;
            if (directive.SpanStart > member.SpanStart
                && directive.SpanStart < member.Span.End)
            {
                if (member is EnumMemberDeclarationSyntax)
                {
                    var containingEnum = ancestors
                        .OfType<EnumDeclarationSyntax>()
                        .FirstOrDefault();
                    if (containingEnum != null)
                        _conditionalInteropTypeStarts.Add(
                            containingEnum.SpanStart);
                }
                else if (member is BaseTypeDeclarationSyntax
                    or DelegateDeclarationSyntax)
                {
                    _conditionalInteropTypeStarts.Add(member.SpanStart);
                }
                else
                {
                    _conditionalInteropMemberStarts.Add(member.SpanStart);
                }
            }

        }
    }

    private static bool IsNestedConditionalDirective(
        DirectiveTriviaSyntax target,
        IReadOnlyList<DirectiveTriviaSyntax> directives)
    {
        var depth = 0;
        foreach (var directive in directives
                     .Where(directive =>
                         directive.SpanStart < target.SpanStart)
                     .OrderBy(directive => directive.SpanStart))
        {
            if (directive is IfDirectiveTriviaSyntax)
                depth++;
            else if (directive is EndIfDirectiveTriviaSyntax)
                depth = Math.Max(0, depth - 1);
        }
        return depth > 0;
    }

    public override void VisitUsingDirective(UsingDirectiveSyntax node)
    {
        if (!_conditionalUsingDirectiveStarts.Contains(node.SpanStart)
            && TryConvertUsingDirective(node, GetTextSpan(node), out var usingNode))
        {
            if (!usingNode.IsGlobal && _context.CurrentNamespace != null)
            {
                usingNode.NamespaceIdentity = _context.CurrentNamespace;
                usingNode.NamespaceScopeId = _context.CurrentNamespaceScopeId;
            }
            _usings.Add(usingNode);
        }

        base.VisitUsingDirective(node);
    }

    private static bool TryConvertUsingDirective(
        UsingDirectiveSyntax node,
        TextSpan span,
        out UsingDirectiveNode usingNode)
    {
        if (node.NamespaceOrType == null)
        {
            usingNode = null!;
            return false;
        }

        usingNode = new UsingDirectiveNode(
            span,
            node.NamespaceOrType.ToString().Replace("@", ""),
            node.Alias?.Name.ToString(),
            node.StaticKeyword.IsKind(SyntaxKind.StaticKeyword),
            node.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword));
        return true;
    }

    private void AddModuleInteropBlock(CSharpInteropBlockNode block)
    {
        if (_conditionalModuleInteropSink != null)
            _conditionalModuleInteropSink.Add(block);
        else
            _moduleInteropBlocks.Add(block);
    }

    private sealed class ConditionalModuleSourceGroup
    {
        public int Start { get; set; }
        public int End { get; set; }
        public bool OwnedByEnclosingDeclaration { get; set; }
        public List<ConditionalModuleSourceBranch> Branches { get; } = new();
    }

    private sealed class ConditionalModuleSourceBranch
    {
        public string? Condition { get; set; }
        public int ContentStart { get; set; }
        public int ContentEnd { get; set; }
        public List<ConditionalModuleSourceGroup> Children { get; } = new();
    }

    private sealed record ConditionalDirectiveFrame(
        ConditionalModuleSourceGroup? Group);

    private void ScanConditionalModuleBlocks(CompilationUnitSyntax root)
    {
        var source = root.SyntaxTree.GetText(_cancellationToken);
        var roots = BuildConditionalModuleSourceTree(root, source);
        var converted = new List<(ConditionalModuleSourceGroup Source, TypePreprocessorBlockNode Node)>();

        foreach (var group in roots)
        {
            _conditionalModuleRanges.Add((group.Start, group.End));
            var node = BuildConditionalModuleNode(group, source);
            if (node != null)
                converted.Add((group, node));
        }

        if (converted.Count == 0)
            return;

        foreach (var usingDirective in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            if (converted.Any(item =>
                    usingDirective.SpanStart >= item.Source.Start
                    && usingDirective.Span.End <= item.Source.End))
            {
                _conditionalUsingDirectiveStarts.Add(usingDirective.SpanStart);
            }
        }
        foreach (var declaration in root.DescendantNodes().Where(node =>
                     node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
        {
            if (converted.Any(item =>
                    declaration.SpanStart >= item.Source.Start
                    && declaration.Span.End <= item.Source.End))
            {
                _conditionalTypeDeclarationStarts.Add(declaration.SpanStart);
            }
        }

        foreach (var (_, node) in converted.OrderBy(item => item.Source.Start))
            _typePreprocessorBlocks.Add(node);

        if (converted.Any(item => ContainsConditionalUsings(item.Node))
            && !_context.UsedFeatures.Contains("conditional-using"))
            _context.RecordFeatureUsage("conditional-using");
        if (!_context.UsedFeatures.Contains("preprocessor-directive"))
            _context.RecordFeatureUsage("preprocessor-directive");
    }

    private static List<ConditionalModuleSourceGroup> BuildConditionalModuleSourceTree(
        CompilationUnitSyntax root,
        Microsoft.CodeAnalysis.Text.SourceText source)
    {
        var roots = new List<ConditionalModuleSourceGroup>();
        var stack = new Stack<ConditionalDirectiveFrame>();
        var directives = root
            .DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.HasStructure)
            .Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>()
            .Where(directive => directive is
                IfDirectiveTriviaSyntax
                or ElifDirectiveTriviaSyntax
                or ElseDirectiveTriviaSyntax
                or EndIfDirectiveTriviaSyntax)
            .OrderBy(directive => directive.SpanStart);

        foreach (var directive in directives)
        {
            var line = source.Lines.GetLineFromPosition(directive.SpanStart);
            switch (directive)
            {
                case IfDirectiveTriviaSyntax ifDirective:
                {
                    ConditionalModuleSourceGroup? group = null;
                    if (IsModuleScopeDirective(ifDirective))
                    {
                        group = new ConditionalModuleSourceGroup
                        {
                            Start = line.Start
                        };
                        group.Branches.Add(new ConditionalModuleSourceBranch
                        {
                            Condition = ifDirective.Condition.ToString(),
                            ContentStart = line.EndIncludingLineBreak
                        });

                        var parent = stack.FirstOrDefault(frame => frame.Group != null)?.Group;
                        if (parent != null)
                            parent.Branches[^1].Children.Add(group);
                        else
                            roots.Add(group);
                    }
                    stack.Push(new ConditionalDirectiveFrame(group));
                    break;
                }
                case ElifDirectiveTriviaSyntax elifDirective when stack.Count > 0:
                {
                    var group = stack.Peek().Group;
                    if (group == null)
                        break;
                    group.Branches[^1].ContentEnd = line.Start;
                    group.Branches.Add(new ConditionalModuleSourceBranch
                    {
                        Condition = elifDirective.Condition.ToString(),
                        ContentStart = line.EndIncludingLineBreak
                    });
                    break;
                }
                case ElseDirectiveTriviaSyntax when stack.Count > 0:
                {
                    var group = stack.Peek().Group;
                    if (group == null)
                        break;
                    group.Branches[^1].ContentEnd = line.Start;
                    group.Branches.Add(new ConditionalModuleSourceBranch
                    {
                        Condition = null,
                        ContentStart = line.EndIncludingLineBreak
                    });
                    break;
                }
                case EndIfDirectiveTriviaSyntax when stack.Count > 0:
                {
                    var group = stack.Pop().Group;
                    if (group != null)
                    {
                        group.Branches[^1].ContentEnd = line.Start;
                        group.End = line.EndIncludingLineBreak;
                    }
                    break;
                }
            }
        }

        while (stack.Count > 0)
        {
            var group = stack.Pop().Group;
            if (group != null)
            {
                group.Branches[^1].ContentEnd = source.Length;
                group.End = source.Length;
            }
        }

        return roots;
    }

    private static bool IsModuleScopeDirective(DirectiveTriviaSyntax directive)
    {
        var position = directive.SpanStart;
        for (var node = directive.ParentTrivia.Token.Parent;
             node != null;
             node = node.Parent)
        {
            if (position < node.SpanStart || position > node.Span.End)
                continue;

            if (node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                return true;

            if (node is BaseTypeDeclarationSyntax
                or DelegateDeclarationSyntax
                or BaseMethodDeclarationSyntax
                or AccessorDeclarationSyntax
                or LocalFunctionStatementSyntax
                or AnonymousFunctionExpressionSyntax
                or StatementSyntax)
            {
                return false;
            }
        }

        return true;
    }

    private TypePreprocessorBlockNode? BuildConditionalModuleNode(
        ConditionalModuleSourceGroup group,
        Microsoft.CodeAnalysis.Text.SourceText source)
    {
        var branches = group.Branches
            .Select(branch =>
            {
                var positionedItems = ParseDirectConditionalItems(branch, source);
                var positionedNested = branch.Children
                    .Where(child => !child.OwnedByEnclosingDeclaration)
                    .Select(child => (
                        Position: child.Start,
                        Node: BuildConditionalModuleNode(child, source)))
                    .Where(item => item.Node != null)
                    .Select(item => (item.Position, Node: item.Node!))
                    .ToList();
                return (
                    branch.Condition,
                    Usings: positionedItems
                        .Where(item => item.Node is UsingDirectiveNode)
                        .Select(item => (UsingDirectiveNode)item.Node)
                        .ToList(),
                    Classes: positionedItems
                        .Where(item => item.Node is ClassDefinitionNode)
                        .Select(item => (ClassDefinitionNode)item.Node)
                        .ToList(),
                    Interfaces: positionedItems
                        .Where(item => item.Node is InterfaceDefinitionNode)
                        .Select(item => (InterfaceDefinitionNode)item.Node)
                        .ToList(),
                    Enums: positionedItems
                        .Where(item => item.Node is EnumDefinitionNode)
                        .Select(item => (EnumDefinitionNode)item.Node)
                        .ToList(),
                    Delegates: positionedItems
                        .Where(item => item.Node is DelegateDefinitionNode)
                        .Select(item => (DelegateDefinitionNode)item.Node)
                        .ToList(),
                    InteropBlocks: positionedItems
                        .Where(item => item.Node is CSharpInteropBlockNode)
                        .Select(item => (CSharpInteropBlockNode)item.Node)
                        .ToList(),
                    Nested: positionedNested.Select(item => item.Node).ToList(),
                    Items: positionedItems
                        .Concat(positionedNested.Select(item =>
                            (item.Position, Node: (AstNode)item.Node)))
                        .OrderBy(item => item.Position)
                        .Select(item => item.Node)
                        .ToList());
            })
            .ToList();

        if (!branches.Any(branch =>
                branch.Items.Count > 0))
        {
            return null;
        }

        TypePreprocessorBlockNode? elseBranch = null;
        for (var index = branches.Count - 1; index >= 1; index--)
        {
            var branch = branches[index];
            elseBranch = new TypePreprocessorBlockNode(
                GetSourceTextSpan(source, group.Start, group.End),
                branch.Condition ?? "",
                branch.Classes,
                branch.Interfaces,
                branch.Enums,
                branch.Delegates,
                elseBranch,
                branch.Usings,
                branch.Nested,
                branch.Items,
                branch.InteropBlocks);
        }

        var first = branches[0];
        return new TypePreprocessorBlockNode(
            GetSourceTextSpan(source, group.Start, group.End),
            first.Condition ?? "IF",
            first.Classes,
            first.Interfaces,
            first.Enums,
            first.Delegates,
            elseBranch,
            first.Usings,
            first.Nested,
            first.Items,
            first.InteropBlocks);
    }

    private List<(int Position, AstNode Node)> ParseDirectConditionalItems(
        ConditionalModuleSourceBranch branch,
        Microsoft.CodeAnalysis.Text.SourceText source)
    {
        if (branch.ContentEnd <= branch.ContentStart)
            return new List<(int, AstNode)>();

        var originalText = source.ToString(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
            branch.ContentStart,
            branch.ContentEnd));
        var ownershipRoot = CSharpSyntaxTree.ParseText(
            originalText,
            _parseOptions).GetCompilationUnitRoot();
        var ownershipMembers = EnumerateConditionalTypeMembers(ownershipRoot)
            .ToList();
        var ownedChildren = new HashSet<ConditionalModuleSourceGroup>();
        foreach (var child in branch.Children)
        {
            var relativeStart = child.Start - branch.ContentStart;
            if (ownershipMembers.Any(member =>
                    member.FullSpan.Start <= relativeStart
                    && member.FullSpan.End >= child.End - branch.ContentStart))
            {
                ownedChildren.Add(child);
                child.OwnedByEnclosingDeclaration = true;
                continue;
            }
            if (GetBraceDepth(originalText, relativeStart) > 0)
            {
                var raw = new CSharpInteropBlockNode(
                    GetAbsoluteTextSpan(
                        source,
                        branch.ContentStart,
                        originalText.Length),
                    originalText,
                    "preprocessor-ownership-fallback",
                    "Inactive conditional ownership was ambiguous; enclosing branch preserved verbatim",
                    InteropMemberKind.Other);
                _context.RecordLoss(
                    ConversionLossKind.InteropPreserved,
                    "preprocessor-ownership-fallback",
                    "Conditional branch preserved verbatim because nested ownership could not be established",
                    source.Lines.GetLineFromPosition(branch.ContentStart)
                        .LineNumber + 1);
                return [(branch.ContentStart, raw)];
            }
        }

        var text = originalText;
        if (branch.Children.Count > 0)
        {
            var chars = text.ToCharArray();
            foreach (var child in branch.Children.Where(child =>
                         !ownedChildren.Contains(child)))
            {
                var start = Math.Max(0, child.Start - branch.ContentStart);
                var end = Math.Min(chars.Length, child.End - branch.ContentStart);
                for (var index = start; index < end; index++)
                {
                    if (chars[index] is not '\r' and not '\n')
                        chars[index] = ' ';
                }
            }

            text = new string(chars);
        }

        var parsed = CSharpSyntaxTree.ParseText(text, _parseOptions)
            .GetCompilationUnitRoot();
        var result = new List<(int Position, AstNode Node)>();
        var covered = new List<Microsoft.CodeAnalysis.Text.TextSpan>();
        if (parsed.GetDiagnostics().Any(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error)
            || parsed.Members.Any(member =>
                member is BaseNamespaceDeclarationSyntax
                    or GlobalStatementSyntax))
        {
            if (parsed.Members.Any(member =>
                    member is BaseNamespaceDeclarationSyntax))
            {
                _context.RecordUnsupportedFeature(
                    "conditional-namespace",
                    text,
                    source.Lines.GetLineFromPosition(
                        branch.ContentStart).LineNumber + 1,
                    FeatureSupport.GetWorkaround(
                        "conditional-namespace"));
            }
            AddRawRemainder(0, text.Length);
            return result;
        }

        foreach (var usingDirective in parsed.Usings)
        {
            if (TryConvertUsingDirective(
                    usingDirective,
                    GetAbsoluteTextSpan(
                        source,
                        branch.ContentStart + usingDirective.SpanStart,
                        usingDirective.Span.Length),
                    out var usingNode))
            {
                result.Add((
                    branch.ContentStart + usingDirective.SpanStart,
                    usingNode));
                covered.Add(usingDirective.FullSpan);
            }
        }
        foreach (var directive in GetDirectCompilerDirectives(parsed))
        {
            var code = directive.ToFullString().TrimEnd('\r', '\n');
            var interop = new CompilerDirectiveNode(
                GetAbsoluteTextSpan(
                    source,
                    branch.ContentStart + directive.SpanStart,
                    directive.Span.Length),
                code,
                GetCompilerDirectiveFeature(directive));
            RecordCompilerDirectivePreservation(
                directive,
                code,
                lineOffset: source.Lines.GetLineFromPosition(branch.ContentStart)
                    .LineNumber);
            result.Add((
                branch.ContentStart + directive.SpanStart,
                interop));
            covered.Add(directive.FullSpan);
        }
        foreach (var member in EnumerateConditionalTypeMembers(parsed))
        {
            if (HasUnsupportedCompilerDirectivePlacement(member))
            {
                var raw = member.ToFullString();
                var absoluteStart =
                    branch.ContentStart + member.FullSpan.Start;
                var interop = new CSharpInteropBlockNode(
                    GetAbsoluteTextSpan(
                        source,
                        absoluteStart,
                        member.FullSpan.Length),
                    raw,
                    "compiler-directive-placement",
                    "Conditional declaration preserved verbatim because a compiler directive occurs in an unmodeled nested scope",
                    GetInteropMemberKind(member));
                _context.RecordLoss(
                    ConversionLossKind.InteropPreserved,
                    "compiler-directive-placement",
                    $"Conditional declaration preserved verbatim because a compiler directive occurs in an unmodeled nested scope: {TruncateForMessage(raw.Trim())}",
                    source.Lines.GetLineFromPosition(absoluteStart)
                        .LineNumber + 1);
                result.Add((absoluteStart, interop));
                covered.Add(member.FullSpan);
                continue;
            }

            _insideConditionalModuleRecovery = true;
            (List<ClassDefinitionNode> classes,
                List<InterfaceDefinitionNode> interfaces,
                List<EnumDefinitionNode> enums,
                List<DelegateDefinitionNode> delegates,
                List<UsingDirectiveNode> usings) converted;
            var branchInterop = new List<CSharpInteropBlockNode>();
            var previousInteropSink = _conditionalModuleInteropSink;
            _conditionalModuleInteropSink = branchInterop;
            try
            {
                converted = ConvertDisabledTypeText(member.ToFullString());
            }
            finally
            {
                _conditionalModuleInteropSink = previousInteropSink;
                _insideConditionalModuleRecovery = false;
            }
            var convertedNodes = converted.classes.Cast<AstNode>()
                         .Concat(converted.interfaces)
                         .Concat(converted.enums)
                         .Concat(converted.delegates)
                         .Concat(branchInterop)
                         .ToList();
            if (convertedNodes.Count == 0)
            {
                AddRawRemainder(member.FullSpan.Start, member.FullSpan.End);
                continue;
            }
            covered.Add(member.FullSpan);
            foreach (var node in convertedNodes)
            {
                result.Add((
                    branch.ContentStart + member.SpanStart,
                    node));
            }
        }
        foreach (var gap in GetUncoveredSpans(text.Length, covered))
            AddRawRemainder(gap.Start, gap.End);
        return result.OrderBy(item => item.Position).ToList();

        void AddRawRemainder(int start, int end)
        {
            if (end <= start)
                return;
            var raw = text[start..end];
            if (string.IsNullOrWhiteSpace(raw))
                return;
            var absoluteStart = branch.ContentStart + start;
            var span = GetAbsoluteTextSpan(
                source,
                absoluteStart,
                end - start);
            var interop = new CSharpInteropBlockNode(
                span,
                raw,
                "preprocessor-unparsed-remainder",
                "Conditional source remainder preserved verbatim",
                InteropMemberKind.Other);
            _context.RecordLoss(
                ConversionLossKind.InteropPreserved,
                "preprocessor-unparsed-remainder",
                $"Conditional source remainder preserved verbatim: {TruncateForMessage(raw.Trim())}",
                source.Lines.GetLineFromPosition(absoluteStart).LineNumber + 1);
            result.Add((absoluteStart, interop));
        }
    }

    private static bool HasUnsupportedCompilerDirectivePlacement(
        SyntaxNode node)
        => node.DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.HasStructure)
            .Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>()
            .Where(IsPreservedCompilerDirective)
            .Any(directive => GetDirectiveScope(directive) == null);

    private static IReadOnlyList<Microsoft.CodeAnalysis.Text.TextSpan>
        GetUncoveredSpans(
            int length,
            IEnumerable<Microsoft.CodeAnalysis.Text.TextSpan> coveredSpans)
    {
        var ordered = coveredSpans
            .Where(span => span.Length > 0)
            .OrderBy(span => span.Start)
            .ToList();
        var gaps = new List<Microsoft.CodeAnalysis.Text.TextSpan>();
        var cursor = 0;
        foreach (var span in ordered)
        {
            if (span.Start > cursor)
            {
                gaps.Add(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                    cursor,
                    span.Start));
            }
            cursor = Math.Max(cursor, span.End);
        }
        if (cursor < length)
        {
            gaps.Add(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                cursor,
                length));
        }
        return gaps;
    }

    private static TextSpan GetAbsoluteTextSpan(
        Microsoft.CodeAnalysis.Text.SourceText source,
        int start,
        int length)
    {
        var line = source.Lines.GetLineFromPosition(
            Math.Min(start, source.Length));
        return new TextSpan(
            start,
            length,
            line.LineNumber + 1,
            start - line.Start + 1);
    }

    private static int GetBraceDepth(string source, int end)
    {
        var depth = 0;
        var inString = false;
        var inChar = false;
        var inLineComment = false;
        var inBlockComment = false;
        var escaped = false;
        for (var index = 0; index < Math.Min(end, source.Length); index++)
        {
            var current = source[index];
            var next = index + 1 < source.Length
                ? source[index + 1]
                : '\0';
            if (inLineComment)
            {
                if (current == '\n')
                    inLineComment = false;
                continue;
            }
            if (inBlockComment)
            {
                if (current == '*' && next == '/')
                {
                    inBlockComment = false;
                    index++;
                }
                continue;
            }
            if (inString || inChar)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }
                if (current == '\\')
                {
                    escaped = true;
                    continue;
                }
                if (inString && current == '"')
                    inString = false;
                else if (inChar && current == '\'')
                    inChar = false;
                continue;
            }
            if (current == '/' && next == '/')
            {
                inLineComment = true;
                index++;
            }
            else if (current == '/' && next == '*')
            {
                inBlockComment = true;
                index++;
            }
            else if (current == '"')
            {
                inString = true;
            }
            else if (current == '\'')
            {
                inChar = true;
            }
            else if (current == '{')
            {
                depth++;
            }
            else if (current == '}')
            {
                depth = Math.Max(0, depth - 1);
            }
        }
        return depth;
    }

    private void PreserveModuleCompilerDirectives(CompilationUnitSyntax root)
    {
        var directives = root.DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.HasStructure)
            .Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>()
            .Where(IsPreservedCompilerDirective)
            .Where(directive => GetDirectiveScope(directive) is
                CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .Where(directive => !_conditionalModuleRanges.Any(range =>
                directive.SpanStart >= range.Start
                && directive.Span.End <= range.End))
            .Select(directive => (
                Position: directive.SpanStart,
                Node: CreateCompilerDirectiveInterop(directive)))
            .ToList();
        if (directives.Count == 0)
            return;

        _moduleCompilerDirectives.AddRange(directives.Select(item => item.Node));
        RebuildModuleItems();
    }

    private void RebuildModuleItems()
    {
        var items = _usings.Cast<AstNode>()
            .Concat(_interfaces)
            .Concat(_classes)
            .Concat(_enums)
            .Concat(_delegates)
            .Concat(_functions)
            .Concat(_moduleInteropBlocks)
            .Concat(_moduleCompilerDirectives)
            .Concat(_typePreprocessorBlocks)
            .Select(node => (Position: node.Span.Start, Node: node))
            .OrderBy(item => item.Position)
            .Select(item => item.Node)
            .ToList();
        _moduleItems.Clear();
        _moduleItems.AddRange(items);
    }

    private static TextSpan GetSourceTextSpan(
        Microsoft.CodeAnalysis.Text.SourceText source,
        int start,
        int end)
    {
        var line = source.Lines.GetLineFromPosition(Math.Min(start, source.Length));
        return TextSpan.FromBounds(
            start,
            Math.Max(start, end),
            line.LineNumber + 1,
            start - line.Start + 1);
    }

    private static IReadOnlyList<DirectiveTriviaSyntax> GetDirectCompilerDirectives(
        SyntaxNode scope)
        => scope.DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.HasStructure)
            .Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>()
            .Where(IsPreservedCompilerDirective)
            .Where(directive => ReferenceEquals(GetDirectiveScope(directive), scope))
            .OrderBy(directive => directive.SpanStart)
            .ToList();

    private static IReadOnlyList<DirectiveTriviaSyntax>
        GetCompilerDirectivesForScopeAndRegions(
            SyntaxNode scope,
            IReadOnlyList<PreprocessorRegion> regions)
        => GetDirectCompilerDirectives(scope)
            .Concat(scope.SyntaxTree.GetRoot()
                .DescendantTrivia(descendIntoTrivia: true)
                .Where(trivia => trivia.HasStructure)
                .Select(trivia => trivia.GetStructure())
                .OfType<DirectiveTriviaSyntax>()
                .Where(IsPreservedCompilerDirective)
                .Where(directive => regions.Any(region =>
                    IsDirectiveInRegion(directive, region))))
            .GroupBy(directive => directive.SpanStart)
            .Select(group => group.First())
            .OrderBy(directive => directive.SpanStart)
            .ToList();

    private static bool IsPreservedCompilerDirective(DirectiveTriviaSyntax directive)
        => directive is DefineDirectiveTriviaSyntax
            or UndefDirectiveTriviaSyntax
            or NullableDirectiveTriviaSyntax
            or PragmaWarningDirectiveTriviaSyntax
            or PragmaChecksumDirectiveTriviaSyntax
            or WarningDirectiveTriviaSyntax
            or ErrorDirectiveTriviaSyntax
            or LineDirectiveTriviaSyntax
            or LineSpanDirectiveTriviaSyntax;

    private static SyntaxNode? GetDirectiveScope(DirectiveTriviaSyntax directive)
    {
        for (var node = directive.ParentTrivia.Token.Parent;
             node != null;
             node = node.Parent)
        {
            if (node is BlockSyntax block
                && (block.Statements.Any(statement =>
                        IsDirectiveInLeadingTrivia(directive, statement))
                    || block.CloseBraceToken.LeadingTrivia.Any(trivia =>
                        trivia.GetStructure()?.SpanStart
                            == directive.SpanStart)))
            {
                return block;
            }
            if (node is TypeDeclarationSyntax type
                && (type.Members.Any(member =>
                        IsDirectiveInLeadingTrivia(directive, member))
                    || type.CloseBraceToken.LeadingTrivia.Any(trivia =>
                        trivia.GetStructure()?.SpanStart
                            == directive.SpanStart)))
            {
                return type;
            }
            if (node is BaseNamespaceDeclarationSyntax namespaceDeclaration
                && (namespaceDeclaration.Usings.Any(usingDirective =>
                        usingDirective.GetLeadingTrivia().Any(trivia =>
                            trivia.GetStructure()?.SpanStart
                                == directive.SpanStart))
                    || namespaceDeclaration.Members.Any(member =>
                        IsDirectiveInLeadingTrivia(directive, member))
                    || namespaceDeclaration is NamespaceDeclarationSyntax blockNamespace
                    && blockNamespace.CloseBraceToken.LeadingTrivia.Any(trivia =>
                        trivia.GetStructure()?.SpanStart
                            == directive.SpanStart)))
            {
                return node.SyntaxTree.GetCompilationUnitRoot();
            }
            if (node is CompilationUnitSyntax compilationUnit
                && (compilationUnit.Usings.Any(usingDirective =>
                        usingDirective.GetLeadingTrivia().Any(trivia =>
                            trivia.GetStructure()?.SpanStart
                                == directive.SpanStart))
                    || compilationUnit.Members.Any(member =>
                        IsDirectiveInLeadingTrivia(directive, member))
                    || compilationUnit.EndOfFileToken.LeadingTrivia.Any(trivia =>
                        trivia.GetStructure()?.SpanStart
                            == directive.SpanStart)))
            {
                return compilationUnit;
            }
        }

        return null;
    }

    private CompilerDirectiveNode CreateCompilerDirectiveInterop(
        DirectiveTriviaSyntax directive)
    {
        var feature = GetCompilerDirectiveFeature(directive);
        var code = directive.ToFullString().TrimEnd('\r', '\n');
        if (_hasEvaluatedNullableContext
            && directive is NullableDirectiveTriviaSyntax nullableDirective)
        {
            code = PreserveNullableWarningsWhileEnablingAnnotations(
                nullableDirective);
        }
        RecordCompilerDirectivePreservation(directive, code);
        var node = new CompilerDirectiveNode(
            GetTextSpan(directive),
            code,
            feature);
        var scope = _namespaceScopes
            .Where(candidate =>
                directive.SpanStart >= candidate.Span.Start
                && directive.Span.End <= candidate.Span.End)
            .OrderBy(candidate => candidate.Span.Length)
            .FirstOrDefault();
        if (scope != null)
            AssociateNamespace(node, scope.FullName, scope.Id);
        return node;
    }

    private static string PreserveNullableWarningsWhileEnablingAnnotations(
        NullableDirectiveTriviaSyntax directive)
    {
        var action = directive.SettingToken.ValueText;
        var target = directive.TargetToken.ValueText;
        var trailingTrivia = directive.EndOfDirectiveToken.LeadingTrivia
            .ToFullString()
            .TrimEnd('\r', '\n');
        var trailing = string.IsNullOrWhiteSpace(trailingTrivia)
            ? ""
            : $" {trailingTrivia.TrimStart()}";

        if (target == "annotations")
            return $"#nullable enable annotations{trailing}";
        if (target == "warnings")
        {
            return $"#nullable {action} warnings{trailing}"
                + Environment.NewLine
                + "#nullable enable annotations";
        }
        if (action is "disable" or "restore")
        {
            return $"#nullable {action} warnings{trailing}"
                + Environment.NewLine
                + "#nullable enable annotations";
        }

        return directive.ToFullString().TrimEnd('\r', '\n');
    }

    private static string GetCompilerDirectiveFeature(
        DirectiveTriviaSyntax directive)
        => RawCSharpFrame.GetCompilerDirectiveFeature(directive) ?? "compiler-directive";

    private void RecordCompilerDirectivePreservation(
        DirectiveTriviaSyntax directive,
        string code,
        int lineOffset = 0)
    {
        var feature = GetCompilerDirectiveFeature(directive);
        var line = directive.GetLocation().GetLineSpan()
            .StartLinePosition.Line + 1 + lineOffset;
        if (FeatureSupport.GetSupportLevel(feature)
            == SupportLevel.NotSupported)
        {
            _context.RecordUnsupportedFeature(
                feature,
                code,
                line,
                FeatureSupport.GetWorkaround(feature));
        }
        else
        {
            _context.RecordFeatureUsage(feature);
        }
    }

    private static IEnumerable<MemberDeclarationSyntax> EnumerateConditionalTypeMembers(
        CompilationUnitSyntax root)
    {
        foreach (var member in root.Members)
        {
            foreach (var result in Enumerate(member))
                yield return result;
        }

        static IEnumerable<MemberDeclarationSyntax> Enumerate(
            MemberDeclarationSyntax member)
        {
            if (member is BaseNamespaceDeclarationSyntax ns)
            {
                foreach (var nested in ns.Members)
                {
                    foreach (var result in Enumerate(nested))
                        yield return result;
                }
                yield break;
            }

            if (member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
                yield return member;
        }
    }

    private static bool ContainsConditionalUsings(TypePreprocessorBlockNode block)
        => block.Usings.Count > 0
            || block.NestedBlocks.Any(ContainsConditionalUsings)
            || block.ElseBranch != null
            && ContainsConditionalUsings(block.ElseBranch);

    private void RemoveUsingsFromScannedPreprocessorBlocks()
    {
        var stripped = _typePreprocessorBlocks
            .Select(RemoveUsingsFromPreprocessorBlock)
            .Where(block => block != null)
            .Cast<TypePreprocessorBlockNode>()
            .ToList();
        _typePreprocessorBlocks.Clear();
        _typePreprocessorBlocks.AddRange(stripped);
    }

    private static TypePreprocessorBlockNode? RemoveUsingsFromPreprocessorBlock(
        TypePreprocessorBlockNode block)
    {
        var nestedMap = block.NestedBlocks.ToDictionary(
            child => child,
            RemoveUsingsFromPreprocessorBlock);
        var nested = nestedMap.Values
            .Where(child => child != null)
            .Cast<TypePreprocessorBlockNode>()
            .ToList();
        var items = new List<AstNode>();
        foreach (var item in block.Items)
        {
            if (item is UsingDirectiveNode)
                continue;
            if (item is TypePreprocessorBlockNode child)
            {
                if (nestedMap[child] is { } strippedChild)
                    items.Add(strippedChild);
                continue;
            }
            items.Add(item);
        }
        var elseBranch = block.ElseBranch == null
            ? null
            : RemoveUsingsFromPreprocessorBlock(block.ElseBranch);
        var hasTypes = items.Count > 0;
        if (!hasTypes && elseBranch == null)
            return null;

        return new TypePreprocessorBlockNode(
            block.Span,
            block.Condition,
            block.Classes,
            block.Interfaces,
            block.Enums,
            block.Delegates,
            elseBranch,
            usings: Array.Empty<UsingDirectiveNode>(),
            nestedBlocks: nested,
            items: items,
            interopBlocks: block.InteropBlocks);
    }

    /// <summary>
    /// Extracts XML doc comment text from a Roslyn node's leading trivia.
    /// Returns a cleaned multi-line string suitable for Calor line comments, or null.
    /// </summary>
    private static string? ExtractDocComment(SyntaxNode node)
    {
        foreach (var trivia in node.GetLeadingTrivia())
        {
            if (!trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) &&
                !trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                continue;

            var structure = trivia.GetStructure();
            if (structure is not DocumentationCommentTriviaSyntax docComment)
                continue;

            var lines = new List<string>();
            foreach (var xmlNode in docComment.Content)
            {
                if (xmlNode is XmlElementSyntax element)
                {
                    var tagName = element.StartTag.Name.ToString();
                    // Extract plain text from element content, stripping inline XML tags
                    var text = ExtractPlainTextFromXml(element.Content);
                    if (tagName == "inheritdoc")
                        lines.Add("@inheritdoc");
                    else if (!string.IsNullOrEmpty(text))
                    {
                        lines.Add(tagName switch
                        {
                            "summary" => text,
                            "param" => $"@param {GetXmlAttributeValue(element.StartTag, "name")} — {text}",
                            "returns" => $"@returns {text}",
                            "remarks" => $"@remarks {text}",
                            "exception" => $"@throws {GetXmlAttributeValue(element.StartTag, "cref")} — {text}",
                            "example" => $"@example {text}",
                            "see" or "seealso" => $"@see {(string.IsNullOrEmpty(GetXmlAttributeValue(element.StartTag, "cref")) ? text : GetXmlAttributeValue(element.StartTag, "cref"))}",
                            "typeparam" => $"@typeparam {GetXmlAttributeValue(element.StartTag, "name")} — {text}",
                            "value" => $"@value {text}",
                            _ => $"@{tagName} {text}"
                        });
                    }
                }
                else if (xmlNode is XmlEmptyElementSyntax emptyElem)
                {
                    // Self-closing tags like <see cref="X"/> at top level
                    var tagName = emptyElem.Name.ToString();
                    // #1647: kept so the generated C# documents the member again (CS1591).
                    if (tagName == "inheritdoc")
                        lines.Add("@inheritdoc");
                    else if (tagName is "see" or "seealso")
                    {
                        var cref = "";
                        foreach (var attr in emptyElem.Attributes)
                        {
                            var attrStr = attr.ToString().Trim();
                            var eqIdx = attrStr.IndexOf('=');
                            if (eqIdx >= 0)
                            {
                                cref = attrStr.Substring(eqIdx + 1).Trim().Trim('"', '\'');
                                break;
                            }
                        }
                        if (!string.IsNullOrEmpty(cref))
                            lines.Add($"@see {cref}");
                    }
                }
            }

            if (lines.Count > 0)
                return string.Join("\n", lines);
        }
        return null;
    }

    /// <summary>
    /// Extracts plain text from XML content, stripping inline tags like see, c, paramref, typeparamref.
    /// </summary>
    private static string ExtractPlainTextFromXml(SyntaxList<XmlNodeSyntax> content)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var node in content)
        {
            switch (node)
            {
                case XmlTextSyntax text:
                    sb.Append(text.ToString().Replace("///", ""));
                    break;
                case XmlElementSyntax elem:
                    // Inline elements like <c>text</c>, <code>text</code>
                    sb.Append(ExtractPlainTextFromXml(elem.Content));
                    break;
                case XmlEmptyElementSyntax empty:
                    // Self-closing like <see cref="X"/>, <paramref name="x"/>
                    foreach (var attr in empty.Attributes)
                    {
                        var str = attr.ToString().Trim();
                        var eqIdx = str.IndexOf('=');
                        if (eqIdx >= 0)
                        {
                            sb.Append(str.Substring(eqIdx + 1).Trim().Trim('"', '\''));
                            break;
                        }
                    }
                    break;
            }
        }
        // Clean up: normalize whitespace and strip embedded carriage returns
        var cleaned = sb.ToString()
            .Replace("\r", "")
            .Split('\n')
            .Select(l => l.TrimStart().TrimStart('/').TrimStart())
            .Where(l => !string.IsNullOrWhiteSpace(l));
        return string.Join(" ", cleaned).Trim();
    }

    /// <summary>
    /// Extracts doc comment and attaches it to an AST node.
    /// </summary>
    private void AttachDocComment(AstNode astNode, SyntaxNode roslynNode)
    {
        if (!_context.PreserveDocumentationComments)
            return;
        var doc = ExtractDocComment(roslynNode);
        if (doc != null)
            astNode.DocComment = doc;
    }

    // #1894: every member kind carries its documentation, so generated C# can emit it (CS1591).
    private T WithDocComment<T>(T node, SyntaxNode syntax) where T : AstNode
    {
        AttachDocComment(node, syntax);
        return node;
    }

    private IEnumerable<T> WithDocComment<T>(IEnumerable<T> nodes, SyntaxNode syntax) where T : AstNode
        => nodes.Select(node => WithDocComment(node, syntax)).ToList();

    /// <summary>
    /// Gets the value of a named XML attribute from a start tag.
    /// </summary>
    private static string GetXmlAttributeValue(XmlElementStartTagSyntax startTag, string attrName)
    {
        foreach (var attr in startTag.Attributes)
        {
            var str = attr.ToString().Trim();
            // Match patterns like: name="value" or cref="Type.Member"
            if (str.StartsWith($"{attrName}=", StringComparison.OrdinalIgnoreCase) ||
                str.StartsWith($"{attrName} =", StringComparison.OrdinalIgnoreCase))
            {
                var eqIdx = str.IndexOf('=');
                if (eqIdx >= 0)
                    return str.Substring(eqIdx + 1).Trim().Trim('"', '\'');
            }
        }
        return "";
    }

    public override void VisitNamespaceDeclaration(NamespaceDeclarationSyntax node)
    {
        VisitNamespaceScope(node, isFileScoped: false);
    }

    public override void VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
    {
        VisitNamespaceScope(node, isFileScoped: true);
    }

    private void VisitNamespaceScope(BaseNamespaceDeclarationSyntax node, bool isFileScoped)
    {
        var declaredName = node.Name.ToString().Replace("@", "");
        var parentScopeId = _context.CurrentNamespaceScopeId;
        var scopeId = _context.GenerateId("ns");
        _context.EnterNamespace(declaredName, scopeId);
        _namespaceScopes.Add(new NamespaceScopeInfo(
            scopeId,
            declaredName,
            _context.CurrentNamespace!,
            parentScopeId,
            isFileScoped,
            GetTextSpan(node)));
        try
        {
            if (node is NamespaceDeclarationSyntax blockNamespace)
                base.VisitNamespaceDeclaration(blockNamespace);
            else
                base.VisitFileScopedNamespaceDeclaration((FileScopedNamespaceDeclarationSyntax)node);
        }
        finally
        {
            _context.ExitNamespace();
        }
    }

    public override void VisitGlobalStatement(GlobalStatementSyntax node)
    {
        _context.RecordFeatureUsage("top-level-statement");
        _pendingStatements.Clear();

        try
        {
            VisitGlobalStatementCore(node);
        }
        catch (MemberInteropEscalationException esc)
        {
            // Top-level statements have no containing member to escalate to —
            // the statement itself is the complete boundary. Preserve it
            // verbatim and count the loss (#770).
            _pendingStatements.Clear();
            _topLevelStatements.Add(PreserveRawStatement(
                GetTextSpan(node), node.Statement.ToFullString(), esc.FeatureName,
                $"Top-level statement preserved as raw C#: {TruncateForMessage(node.Statement.ToString())}",
                node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, node.Statement));
        }
    }

    private void VisitGlobalStatementCore(GlobalStatementSyntax node)
    {
        var unsupported = SyntaxCapabilityClassifier.FindFirst(node.Statement);
        if (unsupported != null)
            throw EscalateExpression(node.Statement, unsupported.FeatureName);

        // Handle chained method calls in local declarations (e.g., var x = a.Where(...).First())
        // Skip chains handled by native operations (string, StringBuilder, regex, char)
        if (node.Statement is LocalDeclarationStatementSyntax chainDecl
            && chainDecl.Declaration.Variables.Count == 1
            && chainDecl.Declaration.Variables[0].Initializer?.Value is InvocationExpressionSyntax chainInit
            && IsChainedInvocation(chainInit)
            && !WouldChainUseNativeOps(chainInit))
        {
            foreach (var stmt in DecomposeChainedLocalDeclaration(chainDecl))
            {
                _topLevelStatements.Add(stmt);
            }
            FlushPendingStatements(_topLevelStatements);
            _context.IncrementConverted();
            return;
        }

        // Handle chained method calls in expression statements
        // Skip chains handled by native operations (string, StringBuilder, regex, char)
        if (node.Statement is ExpressionStatementSyntax exprStmt
            && exprStmt.Expression is InvocationExpressionSyntax chainExpr
            && IsChainedInvocation(chainExpr)
            && !WouldChainUseNativeOps(chainExpr))
        {
            foreach (var stmt in DecomposeChainedExpressionStatement(exprStmt))
            {
                _topLevelStatements.Add(stmt);
            }
            FlushPendingStatements(_topLevelStatements);
            return;
        }

        var statement = ConvertStatement(node.Statement);
        if (statement != null)
        {
            // Flush any hoisted temp binds from expression-level chains
            FlushPendingStatements(_topLevelStatements);
            _topLevelStatements.Add(statement);
            _context.IncrementConverted();
        }
        // Don't call base - we've fully handled this node
    }

    public override void VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
    {
        if (!_insideConditionalModuleRecovery
            && _conditionalTypeDeclarationStarts.Contains(node.SpanStart))
            return;
        if (_conditionalInteropTypeStarts.Contains(node.SpanStart))
        {
            AddModuleInteropBlock(CreateInteropBlock(
                node,
                "conditional-interface-placement",
                InteropMemberKind.Class));
            return;
        }

        // Check for #if wrapping entire type declaration
        if (!_insideTypePreprocessorConversion)
        {
            var ppCondition = GetTypePreprocessorCondition(node);
            if (ppCondition != null)
            {
                _context.RecordFeatureUsage("preprocessor-directive");
                WrapTypeInPreprocessorBlock(node, ppCondition);
                return;
            }
        }

        var unsupported =
            SyntaxCapabilityClassifier.FindUnsupportedInterface(node);
        if (unsupported != null)
        {
            AddModuleInteropBlock(CreateInteropBlock(
                node,
                unsupported.FeatureName,
                InteropMemberKind.Class));
            return;
        }

        _context.RecordFeatureUsage("interface");
        _context.EnterType(node.Identifier.Text);
        try
        {
            var interfaceNode = ConvertInterface(node);
            AssociateTypeNamespace(interfaceNode);
            AttachDocComment(interfaceNode, node);
            _interfaces.Add(interfaceNode);
            _context.Stats.InterfacesConverted++;
            _context.IncrementConverted();
        }
        catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
        {
            AddModuleInteropBlock(CreateInteropBlock(node, "interface", InteropMemberKind.Class));
        }
        finally
        {
            _context.ExitType();
        }
    }

    private InterfaceDefinitionNode ConvertInterface(InterfaceDeclarationSyntax node)
    {
        var unsupported =
            SyntaxCapabilityClassifier.FindUnsupportedInterface(node);
        if (unsupported != null)
            throw EscalateExpression(node, unsupported.FeatureName);

        var id = _context.GenerateId("i");
        var name = node.Identifier.Text;
        var baseInterfaces = node.BaseList?.Types
            .Select(t => t.Type.ToString())
            .ToList() ?? new List<string>();
        var csharpAttrs = ConvertAttributes(node.AttributeLists);
        var typeParameters = ConvertTypeParameters(node.TypeParameterList, node.ConstraintClauses);

        var methods = new List<MethodSignatureNode>();
        var properties = new List<PropertyNode>();
        var indexers = new List<IndexerNode>();
        var interopBlocks = new List<CSharpInteropBlockNode>();
        var preprocessorBlocks = new List<MemberPreprocessorBlockNode>();
        var items = new List<AstNode>();
        var regions = ExtractMemberPreprocessorRegions(node);
        var compilerDirectives = GetCompilerDirectivesForScopeAndRegions(
            node,
            regions);
        EnsureInactiveCompilerDirectives(
            node.SyntaxTree,
            regions,
            compilerDirectives);
        var regionsByStart = regions
            .Where(region => region.ActiveStart < region.ActiveEnd)
            .GroupBy(region => region.ActiveStart)
            .ToDictionary(group => group.Key, group => group.First());
        var covered = regions
            .SelectMany(region => Enumerable.Range(
                region.ActiveStart,
                Math.Max(0, region.ActiveEnd - region.ActiveStart)))
            .ToHashSet();

        foreach (var region in regions.Where(region => region.ActiveStart == region.ActiveEnd))
        {
            var activeDirectives = compilerDirectives
                .Where(directive => directive.IsActive
                    && IsDirectiveInRegion(directive, region)
                    && ReferenceEquals(GetDirectiveScope(directive), node))
                .Select(CreateCompilerDirectiveInterop)
                .Cast<AstNode>()
                .ToList();
            var block = BuildInterfacePreprocessorNode(
                GetTextSpanAt(node.SyntaxTree, region.SourceStart),
                region.Branches,
                activeDirectives);
            preprocessorBlocks.Add(block);
            items.Add(block);
        }

        for (var memberIndex = 0; memberIndex < node.Members.Count; memberIndex++)
        {
            if (regionsByStart.TryGetValue(memberIndex, out var region))
            {
                var activeItems = new List<AstNode>();
                for (var index = region.ActiveStart; index < region.ActiveEnd; index++)
                {
                    _insideMemberPreprocessorRecovery = true;
                    try
                    {
                        var member = node.Members[index];
                        activeItems.Add(CreateInteropBlock(
                            member,
                            member is RecordDeclarationSyntax
                                ? "record-nested-declaration"
                                : "conditional-interface-member",
                            GetInteropMemberKind(member)));
                    }
                    finally
                    {
                        _insideMemberPreprocessorRecovery = false;
                    }
                }
                activeItems.AddRange(compilerDirectives
                    .Where(directive => directive.IsActive
                        && IsDirectiveInRegion(directive, region)
                        && ReferenceEquals(GetDirectiveScope(directive), node))
                    .Select(CreateCompilerDirectiveInterop));
                activeItems = activeItems
                    .OrderBy(item => item.Span.Start)
                    .ToList();
                var block = BuildInterfacePreprocessorNode(
                    GetTextSpanAt(node.SyntaxTree, region.SourceStart),
                    region.Branches,
                    activeItems);
                preprocessorBlocks.Add(block);
                items.Add(block);
                memberIndex = region.ActiveEnd - 1;
                continue;
            }

            if (covered.Contains(memberIndex))
                continue;

            var convertedMember = ConvertInterfaceMember(node.Members[memberIndex], name);
            switch (convertedMember)
            {
                case MethodSignatureNode method:
                    methods.Add(method);
                    items.Add(method);
                    break;
                case PropertyNode property:
                    properties.Add(property);
                    items.Add(property);
                    break;
                case IndexerNode indexer:
                    indexers.Add(indexer);
                    items.Add(indexer);
                    break;
                case CSharpInteropBlockNode interop:
                    interopBlocks.Add(interop);
                    items.Add(interop);
                    break;
            }
        }

        foreach (var directive in compilerDirectives.Where(directive =>
                     !regions.Any(region =>
                         IsDirectiveInRegion(directive, region))))
        {
            items.Add(CreateCompilerDirectiveInterop(directive));
        }
        items = items
            .Select((item, index) => (item, index))
            .OrderBy(entry => entry.item.Span.Start)
            .ThenBy(entry => entry.index)
            .Select(entry => entry.item)
            .ToList();

        return new InterfaceDefinitionNode(
            GetTextSpan(node),
            id,
            name,
            baseInterfaces,
            typeParameters,
            methods,
            properties,
            new AttributeCollection(),
            csharpAttrs,
            indexers: indexers.Count > 0 ? indexers : null,
            interopBlocks: interopBlocks,
            preprocessorBlocks: preprocessorBlocks,
            items: preprocessorBlocks.Count > 0 || compilerDirectives.Count > 0
                ? items
                : null,
            visibility: GetVisibility(node.Modifiers,
                node.Parent is InterfaceDeclarationSyntax ? Visibility.Public
                    : node.Parent is TypeDeclarationSyntax ? Visibility.Private : Visibility.Internal));
    }

    private AstNode? ConvertInterfaceMember(
        MemberDeclarationSyntax member,
        string interfaceName)
    {
        if (_conditionalInteropMemberStarts.Contains(member.SpanStart)
            || _conditionalInteropTypeStarts.Contains(member.SpanStart))
        {
            return CreateInteropBlock(
                member,
                "conditional-unmodeled-placement",
                GetInteropMemberKind(member));
        }
        try
        {
            switch (member)
            {
                case MethodDeclarationSyntax methodSyntax:
                    if (!IsRepresentableInterfaceMethod(methodSyntax))
                    {
                        return CreateInteropBlock(
                            member,
                            "interface-method-semantics",
                            InteropMemberKind.Method);
                    }
                    return WithDocComment(ConvertMethodSignature(methodSyntax), methodSyntax);
                case PropertyDeclarationSyntax or IndexerDeclarationSyntax
                    when GetAccessorInteropFeature((BasePropertyDeclarationSyntax)member) is { } accessorFeature:
                    return CreateInteropBlock(
                        member,
                        accessorFeature,
                        InteropMemberKind.Property);
                case PropertyDeclarationSyntax propertySyntax:
                {
                    if (!IsRepresentableInterfaceProperty(propertySyntax))
                    {
                        return CreateInteropBlock(
                            member,
                            "interface-property-semantics",
                            InteropMemberKind.Property);
                    }
                    var property = ConvertProperty(propertySyntax);
                    AttachDocComment(property, propertySyntax);
                    return property;
                }
                case IndexerDeclarationSyntax indexerSyntax:
                    if (!IsRepresentableInterfaceIndexer(indexerSyntax))
                    {
                        return CreateInteropBlock(
                            member,
                            "interface-indexer-semantics",
                            InteropMemberKind.Property);
                    }
                    return ConvertIndexer(indexerSyntax);
                case RecordDeclarationSyntax recordSyntax:
                    return CreateInteropBlock(
                        recordSyntax,
                        "record-nested-declaration",
                        InteropMemberKind.Class);
                default:
                    if (_context.ShouldPreserveCSharp)
                    {
                        return CreateInteropBlock(
                            member,
                            "interface-member",
                            GetInteropMemberKind(member));
                    }
                    var line = member.GetLocation().GetLineSpan()
                        .StartLinePosition.Line + 1;
                    _context.AddWarning(
                        $"Dropped unsupported interface member of kind '{member.Kind()}' in interface '{interfaceName}'",
                        feature: "unsupported-member",
                        line: line);
                    _context.Stats.MembersDropped++;
                    _context.RecordLoss(
                        ConversionLossKind.Dropped,
                        "unsupported-member",
                        $"Interface member of kind '{member.Kind()}' dropped from interface '{interfaceName}'",
                        line);
                    return null;
            }
        }

        // #1144: an escalation reaches the member boundary in every C#-preserving mode,
        // so evaluating it here must not attribute passthrough.
        catch (Exception ex) when (ex is MemberInteropEscalationException
            ? _context.PreservesCSharp
            : _context.ShouldPreserveCSharp)
        {
            return CreateInteropBlock(
                member,
                "interface-member",
                GetInteropMemberKind(member));
        }
    }

    private static bool IsRepresentableInterfaceMethod(
        MethodDeclarationSyntax method)
        => SyntaxCapabilityClassifier.IsRepresentableInterfaceMethod(method);

    private static bool IsRepresentableInterfaceProperty(
        PropertyDeclarationSyntax property)
        => SyntaxCapabilityClassifier.IsRepresentableInterfaceProperty(property);

    private static bool IsRepresentableInterfaceIndexer(
        IndexerDeclarationSyntax indexer)
        => SyntaxCapabilityClassifier.IsRepresentableInterfaceIndexer(indexer);

    private MemberPreprocessorBlockNode BuildInterfacePreprocessorNode(
        TextSpan span,
        IReadOnlyList<PreprocessorBranch> branches,
        IReadOnlyList<AstNode> activeItems)
    {
        var converted = branches.Select(branch =>
        {
            if (branch.IsActive)
                return (branch.Condition, Items: activeItems.ToList());
            if (string.IsNullOrWhiteSpace(branch.DisabledText))
                return (branch.Condition, Items: new List<AstNode>());

            var code = branch.DisabledText.Trim();
            _context.RecordLoss(
                ConversionLossKind.InteropPreserved,
                "conditional-interface-member",
                $"Inactive interface branch preserved verbatim: {TruncateForMessage(code)}");
            return (
                branch.Condition,
                Items: new List<AstNode>
                {
                    new CSharpInteropBlockNode(
                        TextSpan.Empty,
                        code,
                        "conditional-interface-member",
                        "Inactive interface branch preserved verbatim")
                });
        }).ToList();

        MemberPreprocessorBlockNode? elseBranch = null;
        for (var index = converted.Count - 1; index >= 1; index--)
        {
            var branch = converted[index];
            elseBranch = CreateBranch(branch.Condition ?? "", branch.Items, elseBranch);
        }
        var first = converted.Count > 0
            ? converted[0]
            : (Condition: "UNKNOWN", Items: activeItems.ToList());
        return CreateBranch(first.Condition ?? "UNKNOWN", first.Items, elseBranch);

        MemberPreprocessorBlockNode CreateBranch(
            string condition,
            IReadOnlyList<AstNode> branchItems,
            MemberPreprocessorBlockNode? nestedElse)
            => new(
                span,
                condition,
                Array.Empty<ClassFieldNode>(),
                branchItems.OfType<PropertyNode>().ToList(),
                Array.Empty<ConstructorNode>(),
                Array.Empty<MethodNode>(),
                Array.Empty<EventDefinitionNode>(),
                Array.Empty<OperatorOverloadNode>(),
                nestedElse,
                branchItems.OfType<IndexerNode>().ToList(),
                branchItems.OfType<CSharpInteropBlockNode>().ToList(),
                branchItems);
    }

    private bool UsesUpdatedMemorySafetyRules(CompilationUnitSyntax root)
    {
        // Recognize Roslyn's preview syntax only to preserve it, never to lower it.
#pragma warning disable RSEXPERIMENTAL006
        return _parseOptions.Features.ContainsKey("updated-memory-safety-rules")
            || root.DescendantTokens().Any(token => token.IsKind(SyntaxKind.SafeKeyword)
                || token.IsKind(SyntaxKind.UnsafeKeyword) && token.Parent is UnsafeExpressionSyntax);
#pragma warning restore RSEXPERIMENTAL006
    }

    public override void VisitUnionDeclaration(UnionDeclarationSyntax node)
    {
        if (_insideConditionalModuleRecovery || !_conditionalTypeDeclarationStarts.Contains(node.SpanStart))
            AddModuleInteropBlock(CreateInteropBlock(node, "union", InteropMemberKind.Class));
    }

    public override void VisitClassDeclaration(ClassDeclarationSyntax node)
    {
        if (!_insideConditionalModuleRecovery
            && _conditionalTypeDeclarationStarts.Contains(node.SpanStart))
            return;
        if (_conditionalInteropTypeStarts.Contains(node.SpanStart))
        {
            AddModuleInteropBlock(CreateInteropBlock(
                node,
                "conditional-type-placement",
                InteropMemberKind.Class));
            return;
        }

        if (!_insideTypePreprocessorConversion)
        {
            var ppCondition = GetTypePreprocessorCondition(node);
            if (ppCondition != null)
            {
                _context.RecordFeatureUsage("preprocessor-directive");
                WrapTypeInPreprocessorBlock(node, ppCondition);
                return;
            }
        }

        var unsupported =
            SyntaxCapabilityClassifier.FindDeclaredTypeModifier(node);
        if (unsupported != null)
        {
            AddModuleInteropBlock(CreateInteropBlock(
                node,
                unsupported.FeatureName,
                InteropMemberKind.Class));
            return;
        }

        _context.RecordFeatureUsage("class");
        _context.EnterType(node.Identifier.Text);
        try
        {
            var classNode = ConvertClass(node);
            AssociateTypeNamespace(classNode);
            AttachDocComment(classNode, node);
            _classes.Add(classNode);
            _context.Stats.ClassesConverted++;
            _context.IncrementConverted();
        }
        catch (MemberInteropEscalationException ex)
        {
            AddModuleInteropBlock(CreateInteropBlock(node, ex.FeatureName, InteropMemberKind.Class));
        }
        catch (Exception)
        {
            // Unconditional catch for class conversion — if any class member crashes,
            // wrap the entire class as an interop block instead of failing the file.
            AddModuleInteropBlock(CreateInteropBlock(node, "class", InteropMemberKind.Class));
        }
        finally
        {
            _context.ExitType();
        }
    }

    public override void VisitRecordDeclaration(RecordDeclarationSyntax node)
    {
        if (!_insideConditionalModuleRecovery
            && _conditionalTypeDeclarationStarts.Contains(node.SpanStart))
            return;
        if (_conditionalInteropTypeStarts.Contains(node.SpanStart))
        {
            AddModuleInteropBlock(CreateInteropBlock(
                node,
                "conditional-type-placement",
                InteropMemberKind.Class));
            return;
        }

        if (!_insideTypePreprocessorConversion)
        {
            var ppCondition = GetTypePreprocessorCondition(node);
            if (ppCondition != null)
            {
                _context.RecordFeatureUsage("preprocessor-directive");
                WrapTypeInPreprocessorBlock(node, ppCondition);
                return;
            }
        }

        _context.RecordFeatureUsage("record");
        _context.EnterType(node.Identifier.Text);
        try
        {
            var record = ConvertRecord(node);
            AssociateTypeNamespace(record);
            AttachDocComment(record, node);
            _classes.Add(record);
            _context.Stats.ClassesConverted++;
            _context.IncrementConverted();
        }
        catch (MemberInteropEscalationException ex)
        {
            AddModuleInteropBlock(CreateInteropBlock(node, ex.FeatureName, InteropMemberKind.Class));
        }
        finally
        {
            _context.ExitType();
        }
    }

    public override void VisitStructDeclaration(StructDeclarationSyntax node)
    {
        if (!_insideConditionalModuleRecovery
            && _conditionalTypeDeclarationStarts.Contains(node.SpanStart))
            return;
        if (_conditionalInteropTypeStarts.Contains(node.SpanStart))
        {
            AddModuleInteropBlock(CreateInteropBlock(
                node,
                "conditional-type-placement",
                InteropMemberKind.Class));
            return;
        }

        if (!_insideTypePreprocessorConversion)
        {
            var ppCondition = GetTypePreprocessorCondition(node);
            if (ppCondition != null)
            {
                _context.RecordFeatureUsage("preprocessor-directive");
                WrapTypeInPreprocessorBlock(node, ppCondition);
                return;
            }
        }

        var unsupported =
            SyntaxCapabilityClassifier.FindDeclaredTypeModifier(node);
        if (unsupported?.FeatureName is "ref-struct" or "file-scoped-type")
        {
            AddModuleInteropBlock(CreateInteropBlock(
                node,
                unsupported.FeatureName,
                InteropMemberKind.Class));
            return;
        }

        _context.RecordFeatureUsage("struct");
        _context.EnterType(node.Identifier.Text);
        try
        {
            var classNode = ConvertStruct(node);
            AssociateTypeNamespace(classNode);
            AttachDocComment(classNode, node);
            _classes.Add(classNode);
            _context.Stats.ClassesConverted++;
            _context.IncrementConverted();
        }
        catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
        {
            AddModuleInteropBlock(CreateInteropBlock(node, "struct", InteropMemberKind.Class));
        }
        finally
        {
            _context.ExitType();
        }
    }

    public override void VisitEnumDeclaration(EnumDeclarationSyntax node)
    {
        if (!_insideConditionalModuleRecovery
            && _conditionalTypeDeclarationStarts.Contains(node.SpanStart))
            return;
        if (_conditionalInteropTypeStarts.Contains(node.SpanStart))
        {
            AddModuleInteropBlock(CreateInteropBlock(
                node,
                "conditional-enum-placement",
                InteropMemberKind.Other));
            return;
        }

        if (!_insideTypePreprocessorConversion)
        {
            var ppCondition = GetTypePreprocessorCondition(node);
            if (ppCondition != null)
            {
                _context.RecordFeatureUsage("preprocessor-directive");
                WrapTypeInPreprocessorBlock(node, ppCondition);
                return;
            }

            if (node.DescendantTrivia(descendIntoTrivia: true)
                .Any(trivia => trivia.GetStructure() is IfDirectiveTriviaSyntax))
            {
                _context.RecordFeatureUsage("preprocessor-directive");
                AddModuleInteropBlock(CreateInteropBlock(
                    node,
                    "conditional-enum-member",
                    InteropMemberKind.Other));
                return;
            }
        }

        var unsupported =
            SyntaxCapabilityClassifier.FindDeclaredTypeModifier(node);
        if (unsupported?.FeatureName == "file-scoped-type")
        {
            AddModuleInteropBlock(CreateInteropBlock(
                node,
                unsupported.FeatureName,
                InteropMemberKind.Other));
            return;
        }

        _context.RecordFeatureUsage("enum");
        try
        {
            var id = _context.GenerateId("e");
            var name = node.Identifier.Text;
            var csharpAttrs = ConvertAttributes(node.AttributeLists);

            // Get the underlying type if specified (e.g., : byte, : int)
            string? underlyingType = null;
            if (node.BaseList?.Types.Count > 0)
            {
                var baseTypeName = node.BaseList.Types.First().Type.ToString();
                underlyingType = TypeMapper.CSharpToCalor(baseTypeName);
            }

            // Convert enum members
            var members = new List<EnumMemberNode>();
            foreach (var member in node.Members)
            {
                var memberName = member.Identifier.Text;
                var memberValue = GetEnumMemberValueText(member.EqualsValue);
                var memberAttrs = ConvertAttributes(member.AttributeLists);
                members.Add(WithDocComment(new EnumMemberNode(GetTextSpan(member), memberName, memberValue, memberAttrs,
                    GetTextSpan(member.Identifier)), member));
            }

            var visibility = GetVisibility(node.Modifiers, Visibility.Internal);

            var enumNode = new EnumDefinitionNode(
                GetTextSpan(node),
                id,
                name,
                underlyingType,
                members,
                new AttributeCollection(),
                csharpAttrs,
                visibility);

            AssociateTypeNamespace(enumNode);
            _enums.Add(enumNode);
            AttachDocComment(enumNode, node);
            _context.Stats.EnumsConverted++;
            _context.IncrementConverted();
        }
        catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
        {
            AddModuleInteropBlock(CreateInteropBlock(node, "enum", InteropMemberKind.Other));
        }
    }

    public override void VisitDelegateDeclaration(DelegateDeclarationSyntax node)
    {
        if (!_insideConditionalModuleRecovery
            && _conditionalTypeDeclarationStarts.Contains(node.SpanStart))
            return;
        if (_conditionalInteropTypeStarts.Contains(node.SpanStart))
        {
            AddModuleInteropBlock(CreateInteropBlock(
                node,
                "conditional-delegate-placement",
                InteropMemberKind.Other));
            return;
        }

        var unsupported = SyntaxCapabilityClassifier.FindFirst(node);
        if (unsupported != null)
        {
            if (node.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            {
                AddModuleInteropBlock(CreateInteropBlock(
                    node,
                    unsupported.FeatureName,
                    InteropMemberKind.Other));
                return;
            }
            throw EscalateExpression(node, unsupported.FeatureName);
        }

        // DelegateDefinitionNode emits a public, non-generic, un-attributed
        // delegate with no modifiers. Preserve every declaration outside that
        // exact representable surface verbatim.
        _context.RecordFeatureUsage("delegate");
        try
        {
            var id = _context.GenerateId("del");
            var name = node.Identifier.Text;

            // Convert parameters
            var parameters = ConvertParameters(node.ParameterList);

            // Convert return type
            var returnType = MapDeclarationType(node.ReturnType);
            var output = returnType != "void" ? MarkSemanticCallback(new OutputNode(GetTextSpan(node.ReturnType), returnType), node.ReturnType) : null;

            var delegateNode = new DelegateDefinitionNode(
                GetTextSpan(node),
                id,
                name,
                parameters,
                output,
                effects: null,
                new AttributeCollection());

            AssociateTypeNamespace(delegateNode);
            _delegates.Add(delegateNode);
            _context.IncrementConverted();
        }

        catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
        {
            AddModuleInteropBlock(CreateInteropBlock(node, "delegate", InteropMemberKind.Other));
        }
    }

    private ClassDefinitionNode ConvertClass(ClassDeclarationSyntax node)
    {
        var unsupported =
            SyntaxCapabilityClassifier.FindDeclaredTypeModifier(node);
        if (unsupported != null)
            throw EscalateExpression(node, unsupported.FeatureName);
        if (node.Modifiers.Any(SyntaxKind.UnsafeKeyword))
            throw EscalateExpression(node, "unsafe");

        var id = _context.GenerateId("c");
        var name = node.Identifier.Text;
        var isAbstract = node.Modifiers.Any(SyntaxKind.AbstractKeyword);
        var isSealed = node.Modifiers.Any(SyntaxKind.SealedKeyword);
        var isPartial = node.Modifiers.Any(SyntaxKind.PartialKeyword);
        var isStatic = node.Modifiers.Any(SyntaxKind.StaticKeyword);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);
        var defaultVis = node.Parent is TypeDeclarationSyntax ? Visibility.Private : Visibility.Internal;
        var visibility = GetVisibility(node.Modifiers, defaultVis);

        if (isPartial) _context.RecordFeatureUsage("partial-class");
        if (isStatic) _context.RecordFeatureUsage("static-class");

        string? baseClass = null;
        var interfaces = new List<string>();

        if (node.BaseList != null)
        {
            foreach (var baseType in node.BaseList.Types)
            {
                var typeName = baseType.Type.ToString();
                var symbol = _semanticModel?.GetTypeInfo(baseType.Type).Type;
                if (symbol?.TypeKind == TypeKind.Interface)
                    interfaces.Add(typeName);
                else if (symbol?.TypeKind == TypeKind.Class && baseClass == null)
                    baseClass = typeName;
                else
                    throw EscalateExpression(node, "class-unresolved-base-kind");
            }
        }

        var typeParameters = ConvertTypeParameters(node.TypeParameterList, node.ConstraintClauses);
        var fields = new List<ClassFieldNode>();
        var properties = new List<PropertyNode>();
        var indexers = new List<IndexerNode>();
        var constructors = new List<ConstructorNode>();
        var methods = new List<MethodNode>();
        var events = new List<EventDefinitionNode>();
        var operatorOverloads = new List<OperatorOverloadNode>();

        // Convert C# 12 primary constructor parameters to readonly fields
        // and synthesize a constructor that assigns them.
        if (node.ParameterList != null)
        {
            _context.RecordFeatureUsage("primary-constructor");
            var explicitNames = CollectExplicitMemberNames(node.Members);
            var synthesizedFieldNames = new List<string>();
            foreach (var param in node.ParameterList.Parameters)
            {
                var fieldName = param.Identifier.Text;
                if (explicitNames.Contains(fieldName))
                    continue;
                synthesizedFieldNames.Add(fieldName);
                var fieldTypeName = TypeMapper.CSharpToCalor(param.Type?.ToString() ?? "any");
                var fieldCsharpAttrs = ConvertAttributes(param.AttributeLists);

                fields.Add(new ClassFieldNode(
                    GetTextSpan(param),
                    fieldName,
                    fieldTypeName,
                    Visibility.Private,
                    MethodModifiers.Readonly,
                    defaultValue: null,
                    new AttributeCollection(),
                    fieldCsharpAttrs));
            }

            // Synthesize constructor that assigns primary ctor params to fields
            var ctorId = _context.GenerateId("ctor");
            var ctorParams = ConvertParameters(node.ParameterList);
            var ctorBody = new List<StatementNode>();
            foreach (var fieldName in synthesizedFieldNames)
            {
                var span = GetTextSpan(node.ParameterList);
                ctorBody.Add(new AssignmentStatementNode(
                    span,
                    new FieldAccessNode(span, new ThisExpressionNode(span), fieldName),
                    new ReferenceNode(span, fieldName, isVerbatim: true)));
            }

            ConstructorInitializerNode? initializer = null;
            if (node.BaseList != null)
            {
                foreach (var baseType in node.BaseList.Types)
                {
                    if (baseType is PrimaryConstructorBaseTypeSyntax primaryBase)
                    {
                        var baseArgs = primaryBase.ArgumentList.Arguments
                            .Select(a => ConvertExpression(a.Expression))
                            .ToList();
                        initializer = new ConstructorInitializerNode(
                            GetTextSpan(primaryBase),
                            isBaseCall: true,
                            baseArgs);
                        break;
                    }
                }
            }

            constructors.Add(new ConstructorNode(
                GetTextSpan(node.ParameterList),
                ctorId,
                visibility,
                ctorParams,
                preconditions: Array.Empty<RequiresNode>(),
                initializer,
                ctorBody,
                new AttributeCollection(),
                Array.Empty<CalorAttributeNode>(),
                isStatic: false));
        }

        var interopBlocks = new List<CSharpInteropBlockNode>();
        var preprocessorBlocks = new List<MemberPreprocessorBlockNode>();
        var nestedClasses = new List<ClassDefinitionNode>();
        var nestedInterfaces = new List<InterfaceDefinitionNode>();
        var nestedEnums = new List<EnumDefinitionNode>();
        var nestedDelegates = new List<DelegateDefinitionNode>();

        // Extract member-level preprocessor regions
        var ppRegions = ExtractMemberPreprocessorRegions(node);
        var compilerDirectives = GetCompilerDirectivesForScopeAndRegions(
            node,
            ppRegions);
        EnsureInactiveCompilerDirectives(
            node.SyntaxTree,
            ppRegions,
            compilerDirectives);
        // Index regions by start — use first-wins for safety if duplicates exist
        var ppRegionsByStart = new Dictionary<int, PreprocessorRegion>();
        var ppCoveredIndices = new HashSet<int>();
        foreach (var region in ppRegions)
        {
            if (region.ActiveStart < region.ActiveEnd)
                ppRegionsByStart.TryAdd(region.ActiveStart, region);
            for (int idx = region.ActiveStart; idx < region.ActiveEnd; idx++)
                ppCoveredIndices.Add(idx);
        }

        // Handle PP regions with no active members (all disabled) before the loop
        foreach (var emptyRegion in ppRegions.Where(r => r.ActiveStart == r.ActiveEnd))
        {
            _context.RecordFeatureUsage("preprocessor-directive");
            var activeDirectives = compilerDirectives
                .Where(directive => directive.IsActive
                    && IsDirectiveInRegion(directive, emptyRegion)
                    && ReferenceEquals(GetDirectiveScope(directive), node))
                .Select(CreateCompilerDirectiveInterop)
                .ToList();
            preprocessorBlocks.Add(BuildMemberPreprocessorNode(
                GetTextSpanAt(node.SyntaxTree, emptyRegion.SourceStart),
                emptyRegion.Branches,
                new List<ClassFieldNode>(), new List<PropertyNode>(), new List<ConstructorNode>(),
                new List<MethodNode>(), new List<EventDefinitionNode>(), new List<OperatorOverloadNode>(),
                new List<CSharpInteropBlockNode>(),
                activeDirectives.Cast<AstNode>().ToList()));
        }

        for (int memberIndex = 0; memberIndex < node.Members.Count; memberIndex++)
        {
            // Handle preprocessor regions that cover parsed members
            if (ppRegionsByStart.TryGetValue(memberIndex, out var ppRegion))
            {
                _context.RecordFeatureUsage("preprocessor-directive");
                var span = GetTextSpanAt(node.SyntaxTree, ppRegion.SourceStart);

                // Convert active members
                var ppFields = new List<ClassFieldNode>();
                var ppProperties = new List<PropertyNode>();
                var ppIndexers = new List<IndexerNode>();
                var ppConstructors = new List<ConstructorNode>();
                var ppMethods = new List<MethodNode>();
                var ppEvents = new List<EventDefinitionNode>();
                var ppOperatorOverloads = new List<OperatorOverloadNode>();
                var ppInteropBlocks = new List<CSharpInteropBlockNode>();
                var ppItems = new List<AstNode>();

                for (int bi = ppRegion.ActiveStart; bi < ppRegion.ActiveEnd; bi++)
                {
                    _insideMemberPreprocessorRecovery = true;
                    try
                    {
                        ConvertClassMemberIntoPreprocessor(
                            node.Members[bi], ppFields, ppProperties, ppIndexers, ppConstructors,
                            ppMethods, ppEvents, ppOperatorOverloads,
                            ppInteropBlocks, ppItems);
                    }
                    finally
                    {
                        _insideMemberPreprocessorRecovery = false;
                    }
                }
                foreach (var directive in compilerDirectives.Where(directive =>
                             directive.IsActive
                             && IsDirectiveInRegion(directive, ppRegion)
                             && ReferenceEquals(
                                 GetDirectiveScope(directive),
                                 node)))
                {
                    ppItems.Add(CreateCompilerDirectiveInterop(directive));
                }
                ppItems = ppItems.OrderBy(item => item.Span.Start).ToList();

                preprocessorBlocks.Add(BuildMemberPreprocessorNode(span, ppRegion.Branches,
                    ppFields, ppProperties, ppConstructors, ppMethods, ppEvents,
                    ppOperatorOverloads, ppInteropBlocks, ppItems, ppIndexers));

                memberIndex = ppRegion.ActiveEnd - 1; // loop will increment
                continue;
            }

            if (ppCoveredIndices.Contains(memberIndex))
                continue;

            var member = node.Members[memberIndex];
            if (_conditionalInteropMemberStarts.Contains(member.SpanStart)
                || _conditionalInteropTypeStarts.Contains(member.SpanStart))
            {
                interopBlocks.Add(CreateInteropBlock(
                    member,
                    "conditional-unmodeled-placement",
                    GetInteropMemberKind(member)));
                continue;
            }

            // Handle nested type declarations
            if (member is ClassDeclarationSyntax nestedClass)
            {
                try
                {
                    _context.RecordFeatureUsage("nested-type");
                    _context.EnterType(nestedClass.Identifier.Text);
                    nestedClasses.Add(ConvertClass(nestedClass));
                    _context.ExitType();
                }
                catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
                {
                    _context.ExitType();
                    interopBlocks.Add(CreateInteropBlock(
                        member,
                        GetRequiredCapabilityFeature(ex),
                        InteropMemberKind.Other));
                }
                continue;
            }
            if (member is StructDeclarationSyntax nestedStruct)
            {
                try
                {
                    _context.RecordFeatureUsage("nested-type");
                    _context.EnterType(nestedStruct.Identifier.Text);
                    nestedClasses.Add(ConvertStruct(nestedStruct));
                    _context.ExitType();
                }
                catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
                {
                    _context.ExitType();
                    interopBlocks.Add(CreateInteropBlock(
                        member,
                        GetRequiredCapabilityFeature(ex),
                        InteropMemberKind.Other));
                }
                continue;
            }
            if (member is RecordDeclarationSyntax nestedRecord)
            {
                interopBlocks.Add(CreateInteropBlock(
                    nestedRecord,
                    "record-nested-declaration",
                    InteropMemberKind.Class));
                continue;
            }
            if (member is InterfaceDeclarationSyntax nestedIface)
            {
                try
                {
                    _context.RecordFeatureUsage("nested-type");
                    nestedInterfaces.Add(ConvertInterface(nestedIface));
                }
                catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
                {
                    interopBlocks.Add(CreateInteropBlock(
                        member,
                        GetRequiredCapabilityFeature(ex),
                        InteropMemberKind.Other));
                }
                continue;
            }
            if (member is EnumDeclarationSyntax nestedEnum)
            {
                try
                {
                    var enumUnsupported =
                        SyntaxCapabilityClassifier.FindDeclaredTypeModifier(
                            nestedEnum);
                    if (enumUnsupported?.FeatureName == "file-scoped-type")
                    {
                        throw EscalateExpression(
                            nestedEnum,
                            enumUnsupported.FeatureName);
                    }
                    _context.RecordFeatureUsage("nested-type");
                    var nestedId = _context.GenerateId("e");
                    var nestedName = nestedEnum.Identifier.Text;
                    string? nestedUnderlying = null;
                    if (nestedEnum.BaseList?.Types.Count > 0)
                        nestedUnderlying = TypeMapper.CSharpToCalor(nestedEnum.BaseList.Types.First().Type.ToString());
                    var nestedMembers = nestedEnum.Members
                        .Select(m => new EnumMemberNode(GetTextSpan(m), m.Identifier.Text, GetEnumMemberValueText(m.EqualsValue),
                            ConvertAttributes(m.AttributeLists), GetTextSpan(m.Identifier)))
                        .ToList();
                    var nestedVis = GetVisibility(nestedEnum.Modifiers, Visibility.Private);
                    var nestedAttrs = ConvertAttributes(nestedEnum.AttributeLists);
                    nestedEnums.Add(new EnumDefinitionNode(GetTextSpan(nestedEnum), nestedId, nestedName,
                        nestedUnderlying, nestedMembers, new AttributeCollection(), nestedAttrs, nestedVis));
                }
                catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
                {
                    interopBlocks.Add(CreateInteropBlock(
                        member,
                        GetRequiredCapabilityFeature(ex),
                        InteropMemberKind.Other));
                }
                continue;
            }
            if (member is DelegateDeclarationSyntax nestedDel)
            {
                try
                {
                    _context.RecordFeatureUsage("nested-type");
                    var savedDelegates = _delegates.ToList();
                    _delegates.Clear();
                    VisitDelegateDeclaration(nestedDel);
                    nestedDelegates.AddRange(_delegates);
                    _delegates.Clear();
                    _delegates.AddRange(savedDelegates);
                }
                catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
                {
                    interopBlocks.Add(CreateInteropBlock(
                        member,
                        GetRequiredCapabilityFeature(ex),
                        InteropMemberKind.Other));
                }
                continue;
            }

            try
            {
                ConvertClassMember(member, fields, properties, constructors, methods, events, operatorOverloads, indexers);
            }
            catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
            {
                var kind = member switch
                {
                    MethodDeclarationSyntax => InteropMemberKind.Method,
                    PropertyDeclarationSyntax => InteropMemberKind.Property,
                    IndexerDeclarationSyntax => InteropMemberKind.Property,
                    FieldDeclarationSyntax => InteropMemberKind.Field,
                    ConstructorDeclarationSyntax => InteropMemberKind.Constructor,
                    EventFieldDeclarationSyntax => InteropMemberKind.Event,
                    EventDeclarationSyntax => InteropMemberKind.Event,
                    _ => InteropMemberKind.Other
                };
                interopBlocks.Add(CreateInteropBlock(
                    member,
                    GetRequiredCapabilityFeature(ex),
                    kind));
            }
        }

        var convertedClass = new ClassDefinitionNode(
            GetTextSpan(node),
            id,
            name,
            isAbstract,
            isSealed,
            isPartial,
            isStatic,
            baseClass,
            interfaces,
            typeParameters,
            fields,
            properties,
            constructors,
            methods,
            events,
            operatorOverloads,
            new AttributeCollection(),
            csharpAttrs,
            visibility: visibility,
            interopBlocks: interopBlocks.Count > 0 ? interopBlocks : null,
            preprocessorBlocks: preprocessorBlocks.Count > 0 ? preprocessorBlocks : null,
            nestedClasses: nestedClasses.Count > 0 ? nestedClasses : null,
            nestedInterfaces: nestedInterfaces.Count > 0 ? nestedInterfaces : null,
            nestedEnums: nestedEnums.Count > 0 ? nestedEnums : null,
            indexers: indexers.Count > 0 ? indexers : null,
            nestedDelegates: nestedDelegates.Count > 0 ? nestedDelegates : null,
            items: preprocessorBlocks.Count > 0 || HasOrderSensitiveMemberInitializers(node)
                    || PreservesAnOrderedInitializer(node, interopBlocks)
                ? BuildSourceOrderedClassItems(
                    fields,
                    properties,
                    indexers,
                    constructors,
                    methods,
                    events,
                    operatorOverloads,
                    interopBlocks,
                    preprocessorBlocks,
                    nestedClasses,
                    nestedInterfaces,
                    nestedEnums,
                    nestedDelegates)
                : null,
            isModule: isStatic);
        if (isPartial && IsPartialInitializedAcrossFiles(node))
            _context.PartialsInitializedElsewhere.Add(convertedClass);
        return PreserveTypeCompilerDirectives(node, convertedClass);
    }

    /// <summary>
    /// #1647: this partial type has a part in another file of the semantic context and a
    /// static constructor (explicit, or implicit from a static initializer in any part). A
    /// multi-file build cannot close such a type, so its static initialization is unknown.
    /// </summary>
    private bool IsPartialInitializedAcrossFiles(TypeDeclarationSyntax node) =>
        _semanticModel != null && node.SyntaxTree == _semanticModel.SyntaxTree
        && _semanticModel.GetDeclaredSymbol(node, _cancellationToken) is INamedTypeSymbol type
        && type.DeclaringSyntaxReferences.Any(reference => reference.SyntaxTree != node.SyntaxTree)
        && !type.StaticConstructors.IsEmpty;

    private static HashSet<string> CollectExplicitMemberNames(SyntaxList<MemberDeclarationSyntax> members)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            switch (member)
            {
                case FieldDeclarationSyntax field:
                    foreach (var variable in field.Declaration.Variables)
                        names.Add(variable.Identifier.Text);
                    break;
                case PropertyDeclarationSyntax prop:
                    names.Add(prop.Identifier.Text);
                    break;
            }
        }
        return names;
    }

    private void ConvertClassMember(
        MemberDeclarationSyntax member,
        List<ClassFieldNode> fields,
        List<PropertyNode> properties,
        List<ConstructorNode> constructors,
        List<MethodNode> methods,
        List<EventDefinitionNode> events,
        List<OperatorOverloadNode> operatorOverloads,
        List<IndexerNode>? indexers = null)
    {
        if (member is PropertyDeclarationSyntax or IndexerDeclarationSyntax)
            RefuseIteratorAccessor((BasePropertyDeclarationSyntax)member);
        // A non-native local function is reported as local-function by ConvertBlock.
        if (!member.DescendantNodes()
                .OfType<LocalFunctionStatementSyntax>()
                .Any(local => !IsNativeLocalFunction(local)))
        {
            var unsupported = SyntaxCapabilityClassifier.FindFirst(member);
            if (unsupported != null)
                throw EscalateExpression(member, unsupported.FeatureName);
        }

        switch (member)
        {
            case FieldDeclarationSyntax fieldSyntax:
                fields.AddRange(WithDocComment(ConvertFields(fieldSyntax), fieldSyntax));
                break;
            case PropertyDeclarationSyntax propertySyntax:
                var propNode = ConvertProperty(propertySyntax);
                AttachDocComment(propNode, propertySyntax);
                properties.Add(propNode);
                break;
            case IndexerDeclarationSyntax indexerSyntax:
                indexers?.Add(WithDocComment(ConvertIndexer(indexerSyntax), indexerSyntax));
                break;
            case ConstructorDeclarationSyntax ctorSyntax:
                var ctorNode = ConvertConstructor(ctorSyntax);
                AttachDocComment(ctorNode, ctorSyntax);
                constructors.Add(ctorNode);
                break;
            case MethodDeclarationSyntax methodSyntax:
                var methodNode = ConvertMethod(methodSyntax);
                AttachDocComment(methodNode, methodSyntax);
                methods.Add(methodNode);
                break;
            case OperatorDeclarationSyntax opSyntax:
                operatorOverloads.Add(WithDocComment(ConvertOperatorOverload(opSyntax), opSyntax));
                break;
            case ConversionOperatorDeclarationSyntax convSyntax:
                operatorOverloads.Add(WithDocComment(ConvertConversionOperatorOverload(convSyntax), convSyntax));
                break;
            case EventFieldDeclarationSyntax eventSyntax:
                events.AddRange(WithDocComment(ConvertEventFields(eventSyntax), eventSyntax));
                break;
            case EventDeclarationSyntax eventDeclSyntax:
                events.Add(ConvertEventDeclaration(eventDeclSyntax));
                break;
            case ClassDeclarationSyntax nestedClass:
                _classes.Add(ConvertClass(nestedClass));
                _context.Stats.ClassesConverted++;
                break;
            case StructDeclarationSyntax nestedStruct:
                VisitStructDeclaration(nestedStruct);
                break;
            case InterfaceDeclarationSyntax nestedInterface:
                VisitInterfaceDeclaration(nestedInterface);
                break;
            case EnumDeclarationSyntax nestedEnum:
                VisitEnumDeclaration(nestedEnum);
                break;
            default:
                if (_context.ShouldPreserveCSharp)
                {
                    throw new NotSupportedException($"Unsupported member type: {member.Kind()}");
                }
                var typeName = (member.Parent as TypeDeclarationSyntax)?.Identifier.Text ?? "unknown";
                var dropLine = member.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                _context.AddWarning(
                    $"Dropped unsupported class member of kind '{member.Kind()}' in type '{typeName}'",
                    feature: "unsupported-member",
                    line: dropLine);
                _context.Stats.MembersDropped++;
                _context.RecordLoss(ConversionLossKind.Dropped, "unsupported-member",
                    $"Class member of kind '{member.Kind()}' dropped from type '{typeName}'", dropLine);
                break;
        }
    }

    private ClassDefinitionNode ConvertRecord(RecordDeclarationSyntax node)
    {
        if (FeatureSupport.GetRecordHeaderPreservationFeature(node) is { } headerFeature)
            throw EscalateExpression(node, headerFeature);
        if (ExtractMemberPreprocessorRegions(node).Count > 0)
            throw EscalateExpression(node, "record-conditional-members");

        var id = _context.GenerateId("r");
        var name = node.Identifier.Text;
        var defaultVis = node.Parent is TypeDeclarationSyntax ? Visibility.Private : Visibility.Internal;
        var visibility = GetVisibility(node.Modifiers, defaultVis);

        var typeParameters = ConvertTypeParameters(node.TypeParameterList, node.ConstraintClauses);
        var fields = new List<ClassFieldNode>();
        var properties = new List<PropertyNode>();
        var constructors = new List<ConstructorNode>();
        var methods = new List<MethodNode>();

        string? baseClass = null;
        IReadOnlyList<ExpressionNode>? baseArguments = null;
        var interfaces = new List<string>();
        if (node.BaseList != null)
        {
            foreach (var baseType in node.BaseList.Types)
            {
                var symbol = _semanticModel?.GetTypeInfo(baseType.Type).Type;
                if (symbol?.TypeKind == TypeKind.Interface)
                    interfaces.Add(TypeMapper.CSharpToCalor(baseType.Type.ToString()));
                else if (symbol is INamedTypeSymbol { IsRecord: true, IsValueType: false }
                    || baseType is PrimaryConstructorBaseTypeSyntax)
                {
                    baseClass = TypeMapper.CSharpToCalor(baseType.Type.ToString());
                    if (baseType is PrimaryConstructorBaseTypeSyntax primaryBase)
                    {
                        if (primaryBase.ArgumentList.Arguments.Any(argument =>
                            argument.NameColon != null || !argument.RefKindKeyword.IsKind(SyntaxKind.None)))
                            throw EscalateExpression(node, "record-base-argument-metadata");
                        baseArguments = primaryBase.ArgumentList.Arguments
                            .Select(argument => ConvertExpression(argument.Expression)).ToArray();
                    }
                }
                else
                    throw EscalateExpression(node, "record-unresolved-base-kind");
            }
        }

        var operatorOverloads = new List<OperatorOverloadNode>();
        var indexers = new List<IndexerNode>();

        foreach (var member in node.Members)
        {
            switch (member)
            {
                case FieldDeclarationSyntax fieldSyntax:
                    fields.AddRange(WithDocComment(ConvertFields(fieldSyntax), fieldSyntax));
                    break;
                case PropertyDeclarationSyntax propertySyntax:
                    var propNode2 = ConvertProperty(propertySyntax);
                    AttachDocComment(propNode2, propertySyntax);
                    properties.Add(propNode2);
                    break;
                case IndexerDeclarationSyntax indexerSyntax:
                    indexers.Add(WithDocComment(ConvertIndexer(indexerSyntax), indexerSyntax));
                    break;
                case ConstructorDeclarationSyntax ctorSyntax:
                    var ctorNode2 = ConvertConstructor(ctorSyntax);
                    AttachDocComment(ctorNode2, ctorSyntax);
                    constructors.Add(ctorNode2);
                    break;
                case MethodDeclarationSyntax methodSyntax:
                    var methodNode2 = ConvertMethod(methodSyntax);
                    AttachDocComment(methodNode2, methodSyntax);
                    methods.Add(methodNode2);
                    break;
                case OperatorDeclarationSyntax opSyntax:
                    operatorOverloads.Add(WithDocComment(ConvertOperatorOverload(opSyntax), opSyntax));
                    break;
                case ConversionOperatorDeclarationSyntax convSyntax:
                    operatorOverloads.Add(WithDocComment(ConvertConversionOperatorOverload(convSyntax), convSyntax));
                    break;
                default:
                    throw EscalateExpression(node, "record-member-" + member.Kind());
            }
        }

        var convertedRecord = new ClassDefinitionNode(
            GetTextSpan(node),
            id,
            name,
            isAbstract: node.Modifiers.Any(SyntaxKind.AbstractKeyword),
            isSealed: node.Modifiers.Any(SyntaxKind.SealedKeyword),
            isPartial: node.Modifiers.Any(SyntaxKind.PartialKeyword),
            isStatic: false,
            baseClass: baseClass,
            implementedInterfaces: interfaces,
            typeParameters,
            fields,
            properties,
            constructors,
            methods,
            Array.Empty<EventDefinitionNode>(),
            operatorOverloads,
            new AttributeCollection(),
            ConvertAttributes(node.AttributeLists),
            visibility: visibility,
            indexers: indexers.Count > 0 ? indexers : null,
            identifierSpan: GetTextSpan(node.Identifier),
            // #1524: initializers run in source order (see HasOrderSensitiveMemberInitializers).
            items: HasOrderSensitiveMemberInitializers(node)
                ? BuildSourceOrderedClassItems(fields, properties, indexers, constructors, methods,
                    Array.Empty<EventDefinitionNode>(), operatorOverloads, Array.Empty<CSharpInteropBlockNode>(),
                    Array.Empty<MemberPreprocessorBlockNode>(), Array.Empty<ClassDefinitionNode>(),
                    Array.Empty<InterfaceDefinitionNode>(), Array.Empty<EnumDefinitionNode>(),
                    Array.Empty<DelegateDefinitionNode>())
                : null,
            isRecord: true,
            recordParameters: node.ParameterList == null ? null : ConvertParameters(node.ParameterList),
            recordBaseArguments: baseArguments);
        return PreserveTypeCompilerDirectives(node, convertedRecord);
    }

    private ClassDefinitionNode ConvertStruct(StructDeclarationSyntax node)
    {
        var unsupported =
            SyntaxCapabilityClassifier.FindDeclaredTypeModifier(node);
        if (unsupported?.FeatureName is "ref-struct" or "file-scoped-type")
            throw EscalateExpression(node, unsupported.FeatureName);

        var id = _context.GenerateId("s");
        var name = node.Identifier.Text;
        var isReadOnly = node.Modifiers.Any(SyntaxKind.ReadOnlyKeyword);
        var isPartial = node.Modifiers.Any(SyntaxKind.PartialKeyword);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);
        var defaultVis = node.Parent is TypeDeclarationSyntax ? Visibility.Private : Visibility.Internal;
        var visibility = GetVisibility(node.Modifiers, defaultVis);

        if (isReadOnly)
            _context.RecordFeatureUsage("readonly-struct");
        if (isPartial)
            _context.RecordFeatureUsage("partial-class");

        var typeParameters = ConvertTypeParameters(node.TypeParameterList, node.ConstraintClauses);
        var fields = new List<ClassFieldNode>();
        var properties = new List<PropertyNode>();
        var indexers = new List<IndexerNode>();
        var constructors = new List<ConstructorNode>();
        var methods = new List<MethodNode>();
        var operatorOverloads = new List<OperatorOverloadNode>();
        var events = new List<EventDefinitionNode>();

        // Convert C# 12 primary constructor parameters to readonly fields.
        // Note: structs cannot have base class calls, so no base call synthesis is needed here
        // (unlike ConvertClass which synthesizes a ConstructorNode for PrimaryConstructorBaseTypeSyntax).
        if (node.ParameterList != null)
        {
            _context.RecordFeatureUsage("primary-constructor");
            var explicitNames = CollectExplicitMemberNames(node.Members);
            var synthesizedFieldNames = new List<string>();
            foreach (var param in node.ParameterList.Parameters)
            {
                var fieldName = param.Identifier.Text;
                if (explicitNames.Contains(fieldName))
                    continue;
                synthesizedFieldNames.Add(fieldName);
                var fieldTypeName = TypeMapper.CSharpToCalor(param.Type?.ToString() ?? "any");
                var fieldCsharpAttrs = ConvertAttributes(param.AttributeLists);

                fields.Add(new ClassFieldNode(
                    GetTextSpan(param),
                    fieldName,
                    fieldTypeName,
                    Visibility.Private,
                    MethodModifiers.Readonly,
                    defaultValue: null,
                    new AttributeCollection(),
                    fieldCsharpAttrs));
            }

            // Synthesize constructor that assigns primary ctor params to fields
            var ctorId = _context.GenerateId("ctor");
            var ctorParams = ConvertParameters(node.ParameterList);
            var ctorBody = new List<StatementNode>();
            foreach (var fieldName in synthesizedFieldNames)
            {
                var span = GetTextSpan(node.ParameterList);
                ctorBody.Add(new AssignmentStatementNode(
                    span,
                    new FieldAccessNode(span, new ThisExpressionNode(span), fieldName),
                    new ReferenceNode(span, fieldName, isVerbatim: true)));
            }

            constructors.Add(new ConstructorNode(
                GetTextSpan(node.ParameterList),
                ctorId,
                visibility,
                ctorParams,
                preconditions: Array.Empty<RequiresNode>(),
                initializer: null,
                ctorBody,
                new AttributeCollection(),
                Array.Empty<CalorAttributeNode>(),
                isStatic: false));
        }

        var interopBlocks = new List<CSharpInteropBlockNode>();
        var preprocessorBlocks = new List<MemberPreprocessorBlockNode>();
        var nestedClasses = new List<ClassDefinitionNode>();
        var nestedInterfaces = new List<InterfaceDefinitionNode>();
        var nestedEnums = new List<EnumDefinitionNode>();
        var nestedDelegates = new List<DelegateDefinitionNode>();

        // Extract member-level preprocessor regions
        var ppRegions = ExtractMemberPreprocessorRegions(node);
        var compilerDirectives = GetCompilerDirectivesForScopeAndRegions(
            node,
            ppRegions);
        EnsureInactiveCompilerDirectives(
            node.SyntaxTree,
            ppRegions,
            compilerDirectives);
        var ppRegionsByStart = new Dictionary<int, PreprocessorRegion>();
        var ppCoveredIndices = new HashSet<int>();
        foreach (var region in ppRegions)
        {
            if (region.ActiveStart < region.ActiveEnd)
                ppRegionsByStart.TryAdd(region.ActiveStart, region);
            for (int idx = region.ActiveStart; idx < region.ActiveEnd; idx++)
                ppCoveredIndices.Add(idx);
        }

        // Handle PP regions with no active members (all disabled)
        foreach (var emptyRegion in ppRegions.Where(r => r.ActiveStart == r.ActiveEnd))
        {
            _context.RecordFeatureUsage("preprocessor-directive");
            var activeDirectives = compilerDirectives
                .Where(directive => directive.IsActive
                    && IsDirectiveInRegion(directive, emptyRegion)
                    && ReferenceEquals(GetDirectiveScope(directive), node))
                .Select(CreateCompilerDirectiveInterop)
                .ToList();
            preprocessorBlocks.Add(BuildMemberPreprocessorNode(
                GetTextSpanAt(node.SyntaxTree, emptyRegion.SourceStart),
                emptyRegion.Branches,
                new List<ClassFieldNode>(), new List<PropertyNode>(), new List<ConstructorNode>(),
                new List<MethodNode>(), new List<EventDefinitionNode>(), new List<OperatorOverloadNode>(),
                new List<CSharpInteropBlockNode>(),
                activeDirectives.Cast<AstNode>().ToList()));
        }

        for (int memberIndex = 0; memberIndex < node.Members.Count; memberIndex++)
        {
            if (ppRegionsByStart.TryGetValue(memberIndex, out var ppRegion))
            {
                _context.RecordFeatureUsage("preprocessor-directive");
                var span = GetTextSpanAt(node.SyntaxTree, ppRegion.SourceStart);

                var ppFields = new List<ClassFieldNode>();
                var ppProperties = new List<PropertyNode>();
                var ppIndexers = new List<IndexerNode>();
                var ppConstructors = new List<ConstructorNode>();
                var ppMethods = new List<MethodNode>();
                var ppEvents = new List<EventDefinitionNode>();
                var ppOperatorOverloads = new List<OperatorOverloadNode>();
                var ppInteropBlocks = new List<CSharpInteropBlockNode>();
                var ppItems = new List<AstNode>();

                for (int bi = ppRegion.ActiveStart; bi < ppRegion.ActiveEnd; bi++)
                {
                    _insideMemberPreprocessorRecovery = true;
                    try
                    {
                        ConvertClassMemberIntoPreprocessor(
                            node.Members[bi], ppFields, ppProperties, ppIndexers, ppConstructors,
                            ppMethods, ppEvents, ppOperatorOverloads,
                            ppInteropBlocks, ppItems);
                    }
                    finally
                    {
                        _insideMemberPreprocessorRecovery = false;
                    }
                }
                foreach (var directive in compilerDirectives.Where(directive =>
                             directive.IsActive
                             && IsDirectiveInRegion(directive, ppRegion)
                             && ReferenceEquals(
                                 GetDirectiveScope(directive),
                                 node)))
                {
                    ppItems.Add(CreateCompilerDirectiveInterop(directive));
                }
                ppItems = ppItems.OrderBy(item => item.Span.Start).ToList();

                preprocessorBlocks.Add(BuildMemberPreprocessorNode(span, ppRegion.Branches,
                    ppFields, ppProperties, ppConstructors, ppMethods, ppEvents,
                    ppOperatorOverloads, ppInteropBlocks, ppItems, ppIndexers));

                memberIndex = ppRegion.ActiveEnd - 1; // loop will increment
                continue;
            }

            if (ppCoveredIndices.Contains(memberIndex))
                continue;

            var member = node.Members[memberIndex];
            if (_conditionalInteropMemberStarts.Contains(member.SpanStart)
                || _conditionalInteropTypeStarts.Contains(member.SpanStart))
            {
                interopBlocks.Add(CreateInteropBlock(
                    member,
                    "conditional-unmodeled-placement",
                    GetInteropMemberKind(member)));
                continue;
            }

            // Handle nested type declarations in struct
            if (member is ClassDeclarationSyntax nc)
            {
                try { _context.RecordFeatureUsage("nested-type"); _context.EnterType(nc.Identifier.Text); nestedClasses.Add(ConvertClass(nc)); _context.ExitType(); }
                catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp) { _context.ExitType(); interopBlocks.Add(CreateInteropBlock(member, GetRequiredCapabilityFeature(ex), InteropMemberKind.Other)); }
                continue;
            }
            if (member is StructDeclarationSyntax ns)
            {
                try { _context.RecordFeatureUsage("nested-type"); _context.EnterType(ns.Identifier.Text); nestedClasses.Add(ConvertStruct(ns)); _context.ExitType(); }
                catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp) { _context.ExitType(); interopBlocks.Add(CreateInteropBlock(member, GetRequiredCapabilityFeature(ex), InteropMemberKind.Other)); }
                continue;
            }
            if (member is RecordDeclarationSyntax nestedRecord)
            {
                interopBlocks.Add(CreateInteropBlock(
                    nestedRecord,
                    "record-nested-declaration",
                    InteropMemberKind.Class));
                continue;
            }
            if (member is InterfaceDeclarationSyntax ni)
            {
                try { _context.RecordFeatureUsage("nested-type"); nestedInterfaces.Add(ConvertInterface(ni)); }
                catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp) { interopBlocks.Add(CreateInteropBlock(member, GetRequiredCapabilityFeature(ex), InteropMemberKind.Other)); }
                continue;
            }
            if (member is EnumDeclarationSyntax ne)
            {
                try
                {
                    var enumUnsupported =
                        SyntaxCapabilityClassifier.FindDeclaredTypeModifier(ne);
                    if (enumUnsupported?.FeatureName == "file-scoped-type")
                    {
                        throw EscalateExpression(
                            ne,
                            enumUnsupported.FeatureName);
                    }
                    _context.RecordFeatureUsage("nested-type");
                    var nestedId = _context.GenerateId("e");
                    var nestedName = ne.Identifier.Text;
                    string? nestedUnderlying = null;
                    if (ne.BaseList?.Types.Count > 0)
                        nestedUnderlying = TypeMapper.CSharpToCalor(ne.BaseList.Types.First().Type.ToString());
                    var nestedMembers = ne.Members
                        .Select(m => new EnumMemberNode(GetTextSpan(m), m.Identifier.Text, GetEnumMemberValueText(m.EqualsValue),
                            ConvertAttributes(m.AttributeLists), GetTextSpan(m.Identifier)))
                        .ToList();
                    var nestedVis = GetVisibility(ne.Modifiers, Visibility.Private);
                    var nestedAttrs = ConvertAttributes(ne.AttributeLists);
                    nestedEnums.Add(new EnumDefinitionNode(GetTextSpan(ne), nestedId, nestedName,
                        nestedUnderlying, nestedMembers, new AttributeCollection(), nestedAttrs, nestedVis));
                }
                catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp) { interopBlocks.Add(CreateInteropBlock(member, GetRequiredCapabilityFeature(ex), InteropMemberKind.Other)); }
                continue;
            }
            if (member is DelegateDeclarationSyntax nd)
            {
                try
                {
                    _context.RecordFeatureUsage("nested-type");
                    var savedDelegates = _delegates.ToList();
                    _delegates.Clear();
                    VisitDelegateDeclaration(nd);
                    nestedDelegates.AddRange(_delegates);
                    _delegates.Clear();
                    _delegates.AddRange(savedDelegates);
                }
                catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp) { interopBlocks.Add(CreateInteropBlock(member, GetRequiredCapabilityFeature(ex), InteropMemberKind.Other)); }
                continue;
            }

            try
            {
                ConvertClassMember(member, fields, properties, constructors, methods, events, operatorOverloads, indexers);
            }
            catch (Exception ex) when (ex is MemberInteropEscalationException || _context.ShouldPreserveCSharp)
            {
                var kind = member switch
                {
                    MethodDeclarationSyntax => InteropMemberKind.Method,
                    PropertyDeclarationSyntax => InteropMemberKind.Property,
                    IndexerDeclarationSyntax => InteropMemberKind.Property,
                    FieldDeclarationSyntax => InteropMemberKind.Field,
                    ConstructorDeclarationSyntax => InteropMemberKind.Constructor,
                    EventFieldDeclarationSyntax => InteropMemberKind.Event,
                    EventDeclarationSyntax => InteropMemberKind.Event,
                    _ => InteropMemberKind.Other
                };
                interopBlocks.Add(CreateInteropBlock(
                    member,
                    GetRequiredCapabilityFeature(ex),
                    kind));
            }
        }

        var interfaces = node.BaseList?.Types
            .Select(t => t.Type.ToString())
            .ToList() ?? new List<string>();

        var convertedStruct = new ClassDefinitionNode(
            GetTextSpan(node),
            id,
            name,
            isAbstract: false,
            isSealed: false,
            isPartial: isPartial,
            isStatic: false,
            baseClass: null,
            interfaces,
            typeParameters,
            fields,
            properties,
            constructors,
            methods,
            events,
            operatorOverloads,
            new AttributeCollection(),
            csharpAttrs,
            isStruct: true,
            isReadOnly: isReadOnly,
            visibility: visibility,
            interopBlocks: interopBlocks.Count > 0 ? interopBlocks : null,
            preprocessorBlocks: preprocessorBlocks.Count > 0 ? preprocessorBlocks : null,
            nestedClasses: nestedClasses.Count > 0 ? nestedClasses : null,
            nestedInterfaces: nestedInterfaces.Count > 0 ? nestedInterfaces : null,
            nestedEnums: nestedEnums.Count > 0 ? nestedEnums : null,
            indexers: indexers.Count > 0 ? indexers : null,
            nestedDelegates: nestedDelegates.Count > 0 ? nestedDelegates : null,
            items: preprocessorBlocks.Count > 0 || HasOrderSensitiveMemberInitializers(node)
                    || PreservesAnOrderedInitializer(node, interopBlocks)
                ? BuildSourceOrderedClassItems(
                    fields,
                    properties,
                    indexers,
                    constructors,
                    methods,
                    events,
                    operatorOverloads,
                    interopBlocks,
                    preprocessorBlocks,
                    nestedClasses,
                    nestedInterfaces,
                    nestedEnums,
                    nestedDelegates)
                : null);
        return PreserveTypeCompilerDirectives(node, convertedStruct);
    }

    private static IReadOnlyList<AstNode> BuildSourceOrderedClassItems(
        IEnumerable<ClassFieldNode> fields,
        IEnumerable<PropertyNode> properties,
        IEnumerable<IndexerNode> indexers,
        IEnumerable<ConstructorNode> constructors,
        IEnumerable<MethodNode> methods,
        IEnumerable<EventDefinitionNode> events,
        IEnumerable<OperatorOverloadNode> operators,
        IEnumerable<CSharpInteropBlockNode> interopBlocks,
        IEnumerable<MemberPreprocessorBlockNode> preprocessorBlocks,
        IEnumerable<ClassDefinitionNode> nestedClasses,
        IEnumerable<InterfaceDefinitionNode> nestedInterfaces,
        IEnumerable<EnumDefinitionNode> nestedEnums,
        IEnumerable<DelegateDefinitionNode> nestedDelegates)
        => fields.Cast<AstNode>()
            .Concat(properties)
            .Concat(indexers)
            .Concat(constructors)
            .Concat(methods)
            .Concat(events)
            .Concat(operators)
            .Concat(interopBlocks)
            .Concat(preprocessorBlocks)
            .Concat(nestedClasses)
            .Concat(nestedInterfaces)
            .Concat(nestedEnums)
            .Concat(nestedDelegates)
            .Select((item, index) => (item, index))
            .OrderBy(entry => entry.item.Span.Start)
            .ThenBy(entry => entry.index)
            .Select(entry => entry.item)
            .ToList();

    private ClassDefinitionNode PreserveTypeCompilerDirectives(
        TypeDeclarationSyntax syntax,
        ClassDefinitionNode converted)
    {
        var regions = ExtractMemberPreprocessorRegions(syntax);
        var directives = GetDirectCompilerDirectives(syntax)
            .Where(directive => !regions.Any(region =>
                IsDirectiveInRegion(directive, region)))
            .Select(directive => (
                Position: directive.SpanStart,
                Node: CreateCompilerDirectiveInterop(directive)))
            .ToList();
        if (directives.Count == 0)
            return converted;

        var items = converted.Fields.Cast<AstNode>()
            .Concat(converted.Properties.Except(converted.RecordPositionalProperties))
            .Concat(converted.Indexers)
            .Concat(converted.Constructors.Where(constructor => !ReferenceEquals(constructor, converted.RecordPrimaryConstructor)
                && !ReferenceEquals(constructor, converted.RecordCopyConstructor)))
            .Concat(converted.Methods)
            .Concat(converted.Events)
            .Concat(converted.OperatorOverloads)
            .Concat(converted.InteropBlocks)
            .Concat(converted.PreprocessorBlocks)
            .Concat(converted.NestedClasses)
            .Concat(converted.NestedInterfaces)
            .Concat(converted.NestedEnums)
            .Concat(converted.NestedDelegates)
            .Select(node => (Position: node.Span.Start, Node: node))
            .Concat(directives.Select(item => (item.Position, Node: (AstNode)item.Node)))
            .OrderBy(item => item.Position)
            .Select(item => item.Node)
            .ToList();
        return new ClassDefinitionNode(
            converted.Span,
            converted.Id,
            converted.Name,
            converted.IsAbstract,
            converted.IsSealed,
            converted.IsPartial,
            converted.IsStatic,
            converted.BaseClass,
            converted.ImplementedInterfaces,
            converted.TypeParameters,
            converted.Fields,
            converted.Properties.Except(converted.RecordPositionalProperties).ToArray(),
            converted.Constructors.Where(constructor => !ReferenceEquals(constructor, converted.RecordPrimaryConstructor)
                && !ReferenceEquals(constructor, converted.RecordCopyConstructor)).ToArray(),
            converted.Methods,
            converted.Events,
            converted.OperatorOverloads,
            converted.Attributes,
            converted.CSharpAttributes,
            converted.IsStruct,
            converted.IsReadOnly,
            converted.Visibility,
            interopBlocks: converted.InteropBlocks,
            preprocessorBlocks: converted.PreprocessorBlocks,
            nestedClasses: converted.NestedClasses,
            nestedInterfaces: converted.NestedInterfaces,
            nestedEnums: converted.NestedEnums,
            indexers: converted.Indexers,
            nestedDelegates: converted.NestedDelegates,
            identifierSpan: converted.IdentifierSpan,
            baseClassSpan: converted.BaseClassSpan,
            implementedInterfaceSpans: converted.ImplementedInterfaceSpans,
            items: items,
            isModule: converted.IsModule,
            isRecord: converted.IsRecord,
            recordParameters: converted.RecordParameters,
            recordBaseArguments: converted.RecordBaseArguments);
    }

    private MethodSignatureNode ConvertMethodSignature(MethodDeclarationSyntax node)
    {
        var id = _context.GenerateId("m");
        var name = node.Identifier.Text;
        var typeParameters = ConvertTypeParameters(node.TypeParameterList, node.ConstraintClauses);
        var parameters = ConvertParameters(node.ParameterList);
        var returnType = MapDeclarationType(node.ReturnType);
        var output = returnType != "void" ? MarkSemanticCallback(new OutputNode(GetTextSpan(node.ReturnType), returnType), node.ReturnType) : null;
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        return new MethodSignatureNode(
            GetTextSpan(node),
            id,
            name,
            typeParameters,
            parameters,
            output,
            effects: null,
            new AttributeCollection(),
            csharpAttrs)
        {
            IdentifierSpan = GetTextSpan(node.Identifier)
        };
    }

    private MethodNode ConvertMethod(MethodDeclarationSyntax node)
    {
        if (node.ExplicitInterfaceSpecifier != null)
            throw EscalateExpression(node, "explicit-interface", preserveMember: true);
        _context.RecordFeatureUsage("method");
        _context.EnterMethod(node.Identifier.Text);
        _reassignedVariables = CollectReassignedVariables(node);

        var id = _context.GenerateId("m");
        // Preserve explicit interface qualifier (e.g., IDisposable.Dispose)
        var name = node.ExplicitInterfaceSpecifier != null
            ? $"{node.ExplicitInterfaceSpecifier.Name}.{node.Identifier.Text}"
            : node.Identifier.Text;
        var visibility = GetVisibility(node.Modifiers);
        var modifiers = GetMethodModifiers(node.Modifiers);
        var typeParameters = ConvertTypeParameters(node.TypeParameterList, node.ConstraintClauses);
        var parameters = ConvertParameters(node.ParameterList);

        // Check for async modifier
        var isAsync = node.Modifiers.Any(SyntaxKind.AsyncKeyword);
        var returnTypeStr = node.ReturnType.ToString();
        if (isAsync && (node.ReturnType is PredefinedTypeSyntax predefined
                && predefined.Keyword.IsKind(SyntaxKind.VoidKeyword)
            || _semanticModel?.GetDeclaredSymbol(node, _cancellationToken) is IMethodSymbol
                { ReturnType: INamedTypeSymbol { TypeKind: not TypeKind.Error } nativeReturn }
                && (nativeReturn.Name is not ("Task" or "ValueTask")
                    || nativeReturn.ContainingNamespace.ToDisplayString() != "System.Threading.Tasks")))
            throw EscalateExpression(node, "async-return-signature");

        // For async methods, unwrap Task<T> -> T
        if (isAsync)
        {
            returnTypeStr = UnwrapTaskType(returnTypeStr);
            _context.RecordFeatureUsage("async-method");
        }

        // Track extern methods (P/Invoke)
        if (modifiers.HasFlag(MethodModifiers.Extern))
        {
            _context.RecordFeatureUsage("extern-method");
        }

        var returnType = isAsync
            ? MapAsyncReturnType(node, returnTypeStr)
            : MapDeclarationType(node.ReturnType);
        var output = returnType != "void" ? MarkSemanticCallback(new OutputNode(GetTextSpan(node.ReturnType), returnType), node.ReturnType) : null;
        var body = modifiers.HasFlag(MethodModifiers.Extern)
            ? Array.Empty<StatementNode>()  // extern methods have no body
            : ConvertMethodBody(node.Body, node.ExpressionBody);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        _context.Stats.MethodsConverted++;
        _context.IncrementConverted();
        _context.ExitMethod();

        return new MethodNode(
            GetTextSpan(node),
            id,
            name,
            visibility,
            modifiers,
            typeParameters,
            parameters,
            output,
            effects: null,
            preconditions: Array.Empty<RequiresNode>(),
            postconditions: Array.Empty<EnsuresNode>(),
            body,
            new AttributeCollection(),
            csharpAttrs,
            isAsync);
    }

    private static readonly Dictionary<string, string> OperatorTokenToCilName = new()
    {
        ["+"] = "op_Addition",
        ["-"] = "op_Subtraction",
        ["*"] = "op_Multiply",
        ["/"] = "op_Division",
        ["%"] = "op_Modulus",
        ["=="] = "op_Equality",
        ["!="] = "op_Inequality",
        ["<"] = "op_LessThan",
        [">"] = "op_GreaterThan",
        ["<="] = "op_LessThanOrEqual",
        [">="] = "op_GreaterThanOrEqual",
        ["!"] = "op_LogicalNot",
        ["&"] = "op_BitwiseAnd",
        ["|"] = "op_BitwiseOr",
        ["^"] = "op_ExclusiveOr",
    };

    private MethodNode ConvertOperator(OperatorDeclarationSyntax node)
    {
        _context.RecordFeatureUsage("operator-overload");
        var opToken = node.OperatorToken.Text;
        var paramCount = node.ParameterList.Parameters.Count;

        if (opToken == "==" || opToken == "!=")
            _context.RecordFeatureUsage("equals-operator");

        // Disambiguate unary vs binary for +/-
        string cilName;
        if (opToken == "-" && paramCount == 1)
            cilName = "op_UnaryNegation";
        else if (opToken == "+" && paramCount == 1)
            cilName = "op_UnaryPlus";
        else
            cilName = OperatorTokenToCilName.TryGetValue(opToken, out var name)
                ? name
                : $"op_Unknown_{opToken}";

        var id = _context.GenerateId("m");
        var parameters = ConvertParameters(node.ParameterList);
        var returnType = MapDeclarationType(node.ReturnType);
        var output = returnType != "void" ? MarkSemanticCallback(new OutputNode(GetTextSpan(node.ReturnType), returnType), node.ReturnType) : null;
        var body = ConvertMethodBody(node.Body, node.ExpressionBody);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        _context.Stats.MethodsConverted++;
        _context.IncrementConverted();

        return new MethodNode(
            GetTextSpan(node),
            id,
            cilName,
            Visibility.Public,
            MethodModifiers.Static,
            Array.Empty<TypeParameterNode>(),
            parameters,
            output,
            effects: null,
            preconditions: Array.Empty<RequiresNode>(),
            postconditions: Array.Empty<EnsuresNode>(),
            body,
            new AttributeCollection(),
            csharpAttrs);
    }

    private MethodNode ConvertConversionOperator(ConversionOperatorDeclarationSyntax node)
    {
        var isImplicit = node.ImplicitOrExplicitKeyword.IsKind(SyntaxKind.ImplicitKeyword);
        _context.RecordFeatureUsage(isImplicit ? "implicit-conversion" : "explicit-conversion");

        var cilName = isImplicit ? "op_Implicit" : "op_Explicit";

        var id = _context.GenerateId("m");
        var parameters = ConvertParameters(node.ParameterList);
        var returnType = MapDeclarationType(node.Type);
        var output = new OutputNode(GetTextSpan(node.Type), returnType);
        var body = ConvertMethodBody(node.Body, node.ExpressionBody);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        _context.Stats.MethodsConverted++;
        _context.IncrementConverted();

        return new MethodNode(
            GetTextSpan(node),
            id,
            cilName,
            Visibility.Public,
            MethodModifiers.Static,
            Array.Empty<TypeParameterNode>(),
            parameters,
            output,
            effects: null,
            preconditions: Array.Empty<RequiresNode>(),
            postconditions: Array.Empty<EnsuresNode>(),
            body,
            new AttributeCollection(),
            csharpAttrs);
    }

    private ConstructorNode ConvertConstructor(ConstructorDeclarationSyntax node)
    {
        _context.RecordFeatureUsage("constructor");
        _reassignedVariables = CollectReassignedVariables(node);

        var id = _context.GenerateId("ctor");
        var isStatic = node.Modifiers.Any(SyntaxKind.StaticKeyword);
        var visibility = GetVisibility(node.Modifiers);
        var parameters = ConvertParameters(node.ParameterList);
        var body = ConvertMethodBody(node.Body, node.ExpressionBody);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        ConstructorInitializerNode? initializer = null;
        if (node.Initializer != null)
        {
            var isBase = node.Initializer.ThisOrBaseKeyword.IsKind(SyntaxKind.BaseKeyword);
            // A `this(…)`/`base(…)` argument list runs before the body, so a temp hoisted from
            // it has no statement position: it used to land nowhere and leave the initializer
            // naming an undeclared `_argN` (CS0103). 0.30 writes `new`, lambdas and literals in
            // place, so the arguments stay inline; one that still needs a prelude is preserved.
            var initializerMark = _pendingStatements.Count;
            var args = node.Initializer.ArgumentList.Arguments
                .Select(a => ConvertExpression(a.Expression))
                .ToList();
            if (_pendingStatements.Count > initializerMark || args.Any(IsBlockLambda))
            {
                _pendingStatements.RemoveRange(initializerMark, _pendingStatements.Count - initializerMark);
                throw EscalateExpression(node.Initializer, "conditional-expression-hoisting", preserveMember: true);
            }

            initializer = new ConstructorInitializerNode(
                GetTextSpan(node.Initializer),
                isBase,
                args);
        }

        _context.IncrementConverted();

        return new ConstructorNode(
            GetTextSpan(node),
            id,
            visibility,
            parameters,
            preconditions: Array.Empty<RequiresNode>(),
            initializer,
            body,
            new AttributeCollection(),
            csharpAttrs,
            isStatic);
    }

    private OperatorOverloadNode ConvertOperatorOverload(OperatorDeclarationSyntax node)
    {
        _context.RecordFeatureUsage("operator-overload");

        var id = _context.GenerateId("op");
        var operatorToken = node.OperatorToken.Text;
        var visibility = GetVisibility(node.Modifiers);
        var parameters = ConvertParameters(node.ParameterList);
        var returnType = MapDeclarationType(node.ReturnType);
        var output = MarkSemanticCallback(new OutputNode(GetTextSpan(node.ReturnType), returnType), node.ReturnType);
        var body = ConvertMethodBody(node.Body, node.ExpressionBody);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        var kind = OperatorOverloadNode.ResolveOperatorKind(operatorToken, parameters.Count);

        _context.IncrementConverted();

        return new OperatorOverloadNode(
            GetTextSpan(node),
            id,
            operatorToken,
            kind,
            visibility,
            parameters,
            output,
            preconditions: Array.Empty<RequiresNode>(),
            postconditions: Array.Empty<EnsuresNode>(),
            body,
            new AttributeCollection(),
            csharpAttrs)
        {
            Effects = new EffectsNode(GetTextSpan(node), new Dictionary<string, string>())
        };
    }

    private OperatorOverloadNode ConvertConversionOperatorOverload(ConversionOperatorDeclarationSyntax node)
    {
        var isImplicit = node.ImplicitOrExplicitKeyword.IsKind(SyntaxKind.ImplicitKeyword);
        var operatorToken = isImplicit ? "implicit" : "explicit";

        _context.RecordFeatureUsage(isImplicit ? "implicit-conversion" : "explicit-conversion");

        var id = _context.GenerateId("op");
        var visibility = GetVisibility(node.Modifiers);
        var parameters = ConvertParameters(node.ParameterList);
        var returnType = MapDeclarationType(node.Type);
        var output = new OutputNode(GetTextSpan(node.Type), returnType);
        var body = ConvertMethodBody(node.Body, node.ExpressionBody);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        var kind = isImplicit ? OperatorOverloadKind.Implicit : OperatorOverloadKind.Explicit;

        _context.IncrementConverted();

        return new OperatorOverloadNode(
            GetTextSpan(node),
            id,
            operatorToken,
            kind,
            visibility,
            parameters,
            output,
            preconditions: Array.Empty<RequiresNode>(),
            postconditions: Array.Empty<EnsuresNode>(),
            body,
            new AttributeCollection(),
            csharpAttrs)
        {
            Effects = new EffectsNode(GetTextSpan(node), new Dictionary<string, string>())
        };
    }

    private IReadOnlyList<ClassFieldNode> ConvertFields(FieldDeclarationSyntax node)
    {
        _context.RecordFeatureUsage("field");

        var fields = new List<ClassFieldNode>();
        var visibility = GetVisibility(node.Modifiers);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        var modifiers = MethodModifiers.None;
        if (node.Modifiers.Any(SyntaxKind.ConstKeyword))
            modifiers |= MethodModifiers.Const;
        if (node.Modifiers.Any(SyntaxKind.StaticKeyword))
            modifiers |= MethodModifiers.Static;
        if (node.Modifiers.Any(SyntaxKind.ReadOnlyKeyword))
            modifiers |= MethodModifiers.Readonly;
        if (node.Modifiers.Any(SyntaxKind.RequiredKeyword))
            modifiers |= MethodModifiers.Required;
        if (node.Modifiers.Any(SyntaxKind.VolatileKeyword))
            modifiers |= MethodModifiers.Volatile;

        foreach (var variable in node.Declaration.Variables)
        {
            var typeName = MapDeclarationType(
                node.Declaration.Type,
                declaration: variable);
            var defaultValue = variable.Initializer != null
                ? ConvertExpression(variable.Initializer.Value)
                : null;

            // Block-level collections can't be §FLD defaults. A List/HashSet becomes an inline
            // §LIST/§HSET; any other non-empty one stays C# (#1541, #1595).
            if (defaultValue != null && IsBlockLevelCollection(defaultValue))
            {
                defaultValue = ConvertBlockLevelCollectionToNew(defaultValue, typeName);
            }

            fields.Add(new ClassFieldNode(
                GetTextSpan(variable),
                variable.Identifier.ValueText,
                typeName,
                visibility,
                modifiers,
                defaultValue,
                new AttributeCollection(),
                csharpAttrs));

            _context.Stats.FieldsConverted++;
            _context.IncrementConverted();
        }

        return fields;
    }

    private IReadOnlyList<EventDefinitionNode> ConvertEventFields(EventFieldDeclarationSyntax node)
    {
        _context.RecordFeatureUsage("event-definition");
        if (node.Modifiers.Any(SyntaxKind.StaticKeyword))
            throw EscalateExpression(node, "event-definition", preserveMember: true);
        // #1524 review: §EVT has no initializer, so `event Action E = Make();` lost the handler and
        // never ran Make(). Keep the member as C#.
        if (node.Declaration.Variables.FirstOrDefault(variable => variable.Initializer != null) is { } initialized)
            throw EscalateExpression(initialized, "initializer-interop", preserveMember: true);

        var events = new List<EventDefinitionNode>();
        var visibility = GetVisibility(node.Modifiers);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        foreach (var variable in node.Declaration.Variables)
        {
            var id = _context.GenerateId("evt");
            var delegateType = MapDeclarationType(
                node.Declaration.Type,
                declaration: variable);

            events.Add(new EventDefinitionNode(
                GetTextSpan(variable),
                id,
                variable.Identifier.ValueText,
                visibility,
                delegateType,
                new AttributeCollection()));

            _context.IncrementConverted();
        }

        return events;
    }

    private EventDefinitionNode ConvertEventDeclaration(EventDeclarationSyntax node)
    {
        _context.RecordFeatureUsage("event-definition");
        if (node.ExplicitInterfaceSpecifier != null)
            throw EscalateExpression(node, "explicit-interface", preserveMember: true);
        if (node.Modifiers.Any(SyntaxKind.StaticKeyword))
            throw EscalateExpression(node, "event-definition", preserveMember: true);

        var id = _context.GenerateId("evt");
        var name = node.Identifier.ValueText;
        var visibility = GetVisibility(node.Modifiers);
        var delegateType = MapDeclarationType(node.Type);

        IReadOnlyList<StatementNode>? addBody = null;
        IReadOnlyList<StatementNode>? removeBody = null;

        if (node.AccessorList != null)
        {
            foreach (var accessor in node.AccessorList.Accessors)
            {
                if (accessor.Keyword.IsKind(SyntaxKind.AddKeyword))
                {
                    addBody = ConvertAccessorBody(accessor);
                }
                else if (accessor.Keyword.IsKind(SyntaxKind.RemoveKeyword))
                {
                    removeBody = ConvertAccessorBody(accessor);
                }
            }
        }

        _context.IncrementConverted();

        return new EventDefinitionNode(
            GetTextSpan(node),
            id,
            name,
            visibility,
            delegateType,
            new AttributeCollection(),
            addBody,
            removeBody);
    }

    private PropertyNode ConvertProperty(PropertyDeclarationSyntax node)
    {
        RefuseIteratorAccessor(node);
        // #1647: Calor has no explicit interface implementation; dropping the qualifier would
        // turn the member into a public one (or collide with a same-named member).
        if (node.ExplicitInterfaceSpecifier != null)
            throw EscalateExpression(node, "explicit-interface", preserveMember: true);
        _context.RecordFeatureUsage("property");

        var name = node.Identifier.Text;
        var typeName = MapDeclarationType(node.Type);
        var defaultVis = node.Parent is InterfaceDeclarationSyntax ? Visibility.Public : Visibility.Private;
        var visibility = GetVisibility(node.Modifiers, defaultVis);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        PropertyAccessorNode? getter = null;
        PropertyAccessorNode? setter = null;
        PropertyAccessorNode? initer = null;

        var isAutoProperty = node.AccessorList != null &&
            node.AccessorList.Accessors.All(a => a.Body == null && a.ExpressionBody == null);

        if (node.AccessorList != null)
        {
            foreach (var accessor in node.AccessorList.Accessors)
            {
                var accessorVisibility = accessor.Modifiers.Any()
                    ? GetVisibility(accessor.Modifiers)
                    : visibility;
                var accessorAttrs = ConvertAttributes(accessor.AttributeLists);

                if (accessor.Keyword.IsKind(SyntaxKind.GetKeyword))
                {
                    getter = new PropertyAccessorNode(
                        GetTextSpan(accessor),
                        PropertyAccessorNode.AccessorKind.Get,
                        accessorVisibility,
                        preconditions: Array.Empty<RequiresNode>(),
                        body: ConvertAccessorBody(accessor),
                        new AttributeCollection(),
                        accessorAttrs);
                }
                else if (accessor.Keyword.IsKind(SyntaxKind.SetKeyword))
                {
                    setter = new PropertyAccessorNode(
                        GetTextSpan(accessor),
                        PropertyAccessorNode.AccessorKind.Set,
                        accessorVisibility,
                        preconditions: Array.Empty<RequiresNode>(),
                        body: ConvertAccessorBody(accessor),
                        new AttributeCollection(),
                        accessorAttrs);
                }
                else if (accessor.Keyword.IsKind(SyntaxKind.InitKeyword))
                {
                    initer = new PropertyAccessorNode(
                        GetTextSpan(accessor),
                        PropertyAccessorNode.AccessorKind.Init,
                        accessorVisibility,
                        preconditions: Array.Empty<RequiresNode>(),
                        body: ConvertAccessorBody(accessor),
                        new AttributeCollection(),
                        accessorAttrs);
                }
            }
        }
        else if (node.ExpressionBody != null)
        {
            // Expression-bodied property (getter only)
            getter = new PropertyAccessorNode(
                GetTextSpan(node),
                PropertyAccessorNode.AccessorKind.Get,
                visibility,
                preconditions: Array.Empty<RequiresNode>(),
                body: new List<StatementNode>
                {
                    new ReturnStatementNode(
                        GetTextSpan(node.ExpressionBody),
                        ConvertExpression(node.ExpressionBody.Expression))
                },
                new AttributeCollection());
        }

        var defaultValue = node.Initializer != null
            ? ConvertExpression(node.Initializer.Value)
            : null;

        // #1524: an auto-property default with an object initializer stays a default
        // (`= §NEW{T} A = x §/NEW`). It used to become a getter body that built a new object on
        // every read, so identity and later writes through the setter were lost.

        // Block-level collections can't be §PROP defaults. A List/HashSet becomes an inline
        // §LIST/§HSET; any other non-empty one stays C# (#1541, #1595).
        if (defaultValue != null && IsBlockLevelCollection(defaultValue))
        {
            defaultValue = ConvertBlockLevelCollectionToNew(defaultValue, typeName);
        }

        _context.Stats.PropertiesConverted++;
        _context.IncrementConverted();

        var propId = _context.GenerateId("p");
        var modifiers = GetMethodModifiers(node.Modifiers);
        return new PropertyNode(
            GetTextSpan(node),
            propId,
            name,
            typeName,
            visibility,
            modifiers,
            getter,
            setter,
            initer,
            defaultValue,
            new AttributeCollection(),
            csharpAttrs);
    }

    private IndexerNode ConvertIndexer(IndexerDeclarationSyntax node)
    {
        RefuseIteratorAccessor(node);
        if (node.ExplicitInterfaceSpecifier != null)
            throw EscalateExpression(node, "explicit-interface", preserveMember: true);
        _context.RecordFeatureUsage("indexer");

        var typeName = MapDeclarationType(node.Type);
        var defaultVis = node.Parent is InterfaceDeclarationSyntax ? Visibility.Public : Visibility.Private;
        var visibility = GetVisibility(node.Modifiers, defaultVis);
        var csharpAttrs = ConvertAttributes(node.AttributeLists);

        // #943 (D1 RO-UNS-1): by-reference indexer parameters are preserved.
        if (node.ParameterList.Parameters.FirstOrDefault(IsByReferenceParameter) is { } byReferenceParameter)
            throw EscalateExpression(byReferenceParameter, "in-parameter");

        // Convert parameters (indexers use BracketedParameterListSyntax)
        var parameters = node.ParameterList.Parameters
            .Select(p =>
            {
                var modifier = ParameterModifier.None;
                if (p.Modifiers.Any(SyntaxKind.RefKeyword)) modifier |= ParameterModifier.Ref;
                if (p.Modifiers.Any(SyntaxKind.InKeyword)) modifier |= ParameterModifier.In;
                if (p.Modifiers.Any(SyntaxKind.ParamsKeyword)) modifier |= ParameterModifier.Params;
                ExpressionNode? defaultValue = null;
                if (p.Default != null)
                {
                    defaultValue = ConvertExpression(p.Default.Value);
                }
                var paramAttrs = ConvertAttributes(p.AttributeLists);
                return new ParameterNode(
                    GetTextSpan(p),
                    p.Identifier.ValueText,
                    p.Type == null
                        ? "any"
                        : MapDeclarationType(p.Type),
                    modifier,
                    new AttributeCollection(),
                    paramAttrs,
                    defaultValue);
            })
            .ToList() as IReadOnlyList<ParameterNode>;

        PropertyAccessorNode? getter = null;
        PropertyAccessorNode? setter = null;
        PropertyAccessorNode? initer = null;

        if (node.AccessorList != null)
        {
            foreach (var accessor in node.AccessorList.Accessors)
            {
                var accessorVisibility = accessor.Modifiers.Any()
                    ? GetVisibility(accessor.Modifiers)
                    : visibility;
                var accessorAttrs = ConvertAttributes(accessor.AttributeLists);

                if (accessor.Keyword.IsKind(SyntaxKind.GetKeyword))
                {
                    getter = new PropertyAccessorNode(
                        GetTextSpan(accessor),
                        PropertyAccessorNode.AccessorKind.Get,
                        accessorVisibility,
                        preconditions: Array.Empty<RequiresNode>(),
                        body: ConvertAccessorBody(accessor),
                        new AttributeCollection(),
                        accessorAttrs);
                }
                else if (accessor.Keyword.IsKind(SyntaxKind.SetKeyword))
                {
                    setter = new PropertyAccessorNode(
                        GetTextSpan(accessor),
                        PropertyAccessorNode.AccessorKind.Set,
                        accessorVisibility,
                        preconditions: Array.Empty<RequiresNode>(),
                        body: ConvertAccessorBody(accessor),
                        new AttributeCollection(),
                        accessorAttrs);
                }
                else if (accessor.Keyword.IsKind(SyntaxKind.InitKeyword))
                {
                    initer = new PropertyAccessorNode(
                        GetTextSpan(accessor),
                        PropertyAccessorNode.AccessorKind.Init,
                        accessorVisibility,
                        preconditions: Array.Empty<RequiresNode>(),
                        body: ConvertAccessorBody(accessor),
                        new AttributeCollection(),
                        accessorAttrs);
                }
            }
        }
        else if (node.ExpressionBody != null)
        {
            // Expression-bodied indexer (getter only)
            getter = new PropertyAccessorNode(
                GetTextSpan(node),
                PropertyAccessorNode.AccessorKind.Get,
                visibility,
                preconditions: Array.Empty<RequiresNode>(),
                body: new List<StatementNode>
                {
                    new ReturnStatementNode(
                        GetTextSpan(node.ExpressionBody),
                        ConvertExpression(node.ExpressionBody.Expression))
                },
                new AttributeCollection());
        }

        _context.Stats.PropertiesConverted++;
        _context.IncrementConverted();

        var indexerId = _context.GenerateId("ix");
        var modifiers = GetMethodModifiers(node.Modifiers);
        return new IndexerNode(
            GetTextSpan(node),
            indexerId,
            typeName,
            visibility,
            modifiers,
            parameters,
            getter,
            setter,
            initer,
            new AttributeCollection(),
            csharpAttrs);
    }

    /// <summary>
    /// #1550: a body's own reassigned locals decide which of its bindings are mutable. Accessor and
    /// operator bodies used to inherit the set of whichever method was converted last, so a getter
    /// that reassigns a local (`var m = x; m = m.Where(p);`) emitted an immutable binding that the
    /// binder now rejects (Calor0213). The set is widened for the body and restored after it.
    /// </summary>
    private IReadOnlyList<StatementNode> WithBodyReassignments(SyntaxNode? body, Func<IReadOnlyList<StatementNode>> convert)
    {
        if (body == null)
            return convert();
        var saved = _reassignedVariables;
        _reassignedVariables = new HashSet<string>(saved);
        _reassignedVariables.UnionWith(CollectReassignedVariables(body));
        try
        {
            return convert();
        }
        finally
        {
            _reassignedVariables = saved;
        }
    }

    private IReadOnlyList<StatementNode> ConvertAccessorBody(AccessorDeclarationSyntax accessor)
        => WithBodyReassignments(accessor, () => ConvertAccessorBodyCore(accessor));

    private IReadOnlyList<StatementNode> ConvertAccessorBodyCore(AccessorDeclarationSyntax accessor)
    {
        if (accessor.Body != null)
        {
            return ConvertBlock(accessor.Body);
        }
        else if (accessor.ExpressionBody != null)
        {
            var span = GetTextSpan(accessor.ExpressionBody);
            // Setters/init accessors: expression is a statement (assignment, method call, etc.)
            if (accessor.Keyword.IsKind(SyntaxKind.SetKeyword) || accessor.Keyword.IsKind(SyntaxKind.InitKeyword))
            {
                if (accessor.ExpressionBody.Expression is AssignmentExpressionSyntax tupleAssign
                    && IsTupleAssignment(tupleAssign))
                {
                    return [ConvertTupleAssignmentStatement(tupleAssign, span)];
                }
                // #1632 audit: statements the expression hoists go in front of it, in the body.
                _pendingStatements.Clear();
                var stmt = ConvertExpressionToStatement(accessor.ExpressionBody.Expression, span);
                var setterBody = new List<StatementNode>();
                FlushPendingStatements(setterBody);
                if (stmt != null)
                    setterBody.Add(stmt);
                return setterBody;
            }
            // Getters: expression is a return value
            _pendingStatements.Clear();
            var returned = ConvertExpression(accessor.ExpressionBody.Expression);
            var getterBody = new List<StatementNode>();
            FlushPendingStatements(getterBody);
            getterBody.Add(new ReturnStatementNode(span, returned));
            return getterBody;
        }
        return Array.Empty<StatementNode>();
    }

    /// <summary>The local-function slice representable as a same-point lambda binding.
    /// Forward, mutual-recursive and method-group uses retain their original C# declaration.</summary>
    private bool IsNativeLocalFunction(LocalFunctionStatementSyntax local)
        => IsNativeLocalFunction(local, out _);

    private bool IsNativeLocalFunction(LocalFunctionStatementSyntax local, out bool selfRecursive)
    {
        selfRecursive = false;
        if (local.Parent is not BlockSyntax { Parent: MethodDeclarationSyntax }
            || local.AttributeLists.Count > 0
            || local.TypeParameterList != null
            || local.ConstraintClauses.Count > 0
            || local.Modifiers.Any(modifier => !modifier.IsKind(SyntaxKind.StaticKeyword))
            || local.ReturnType is RefTypeSyntax
            || local.ParameterList.Parameters.Any(parameter =>
                parameter.Modifiers.Count > 0 || parameter.Default != null
                || parameter.AttributeLists.Count > 0 || parameter.Type == null)
            || local.DescendantNodes().Any(node =>
                node is YieldStatementSyntax or LocalFunctionStatementSyntax))
            return false;
        if (_semanticModel == null || local.SyntaxTree != _semanticModel.SyntaxTree
            || _semanticModel.GetDeclaredSymbol(local) is not IMethodSymbol symbol
            || symbol.Parameters.Length > 16
            || !CanUseDelegateType(symbol.ReturnType)
            || symbol.Parameters.Any(parameter => !CanUseDelegateType(parameter.Type)))
            return false;
        if (!HasOnlySamePointCalls(local, symbol, out selfRecursive)
            || CapturesEnclosingState(local, checkStatic: selfRecursive))
            return false;
        if (selfRecursive)
        {
            var method = (MethodDeclarationSyntax)local.Parent.Parent!;
            if (method.TypeParameterList != null || method.Modifiers.Any(SyntaxKind.AsyncKeyword)
                || method.DescendantNodes().Any(node => node is YieldStatementSyntax)
                || local.DescendantNodes().Any(node => node is AnonymousFunctionExpressionSyntax
                    or CheckedExpressionSyntax or CheckedStatementSyntax)
                || symbol.ReturnType.TypeKind == TypeKind.Dynamic
                || symbol.Parameters.Any(parameter => parameter.Type.TypeKind == TypeKind.Dynamic
                    || parameter.Name == local.Identifier.ValueText))
                return false;
            var region = (SyntaxNode?)local.Body ?? local.ExpressionBody?.Expression;
            if (region == null || _semanticModel.AnalyzeDataFlow(region) is not { Succeeded: true } flow
                || flow.VariablesDeclared.Any(variable => variable.Name == local.Identifier.ValueText)
                || !IsPureRecursiveScalar(symbol.ReturnType)
                || symbol.Parameters.Any(parameter => !IsPureRecursiveScalar(parameter.Type))
                || _semanticModel.GetOperation(region) is not { } operation
                || !IsPureRecursiveOperation(operation, symbol))
                return false;
        }
        return true;
    }

    private static bool CanUseDelegateType(ITypeSymbol type) =>
        !type.IsRefLikeType && type.TypeKind is not (TypeKind.Error or TypeKind.Pointer or TypeKind.FunctionPointer);

    private static bool IsPureRecursiveScalar(ITypeSymbol? type) => type?.SpecialType is
        SpecialType.System_Boolean or SpecialType.System_Char
        or SpecialType.System_SByte or SpecialType.System_Byte
        or SpecialType.System_Int16 or SpecialType.System_UInt16
        or SpecialType.System_Int32 or SpecialType.System_UInt32
        or SpecialType.System_Int64 or SpecialType.System_UInt64
        or SpecialType.System_Single or SpecialType.System_Double;

    // The self binding's empty invocation row is derived from the entire resolved
    // body, not from the signature or a syntactically recursive return expression.
    private static bool IsPureRecursiveOperation(IOperation operation, IMethodSymbol self)
    {
        var allowed = operation switch
        {
            Microsoft.CodeAnalysis.Operations.IBlockOperation
                or Microsoft.CodeAnalysis.Operations.IReturnOperation
                or Microsoft.CodeAnalysis.Operations.IConditionalOperation
                or Microsoft.CodeAnalysis.Operations.IVariableDeclarationGroupOperation
                or Microsoft.CodeAnalysis.Operations.IVariableDeclarationOperation
                or Microsoft.CodeAnalysis.Operations.IVariableInitializerOperation => true,
            Microsoft.CodeAnalysis.Operations.IVariableDeclaratorOperation variable =>
                variable.Symbol.RefKind == RefKind.None && IsPureRecursiveScalar(variable.Symbol.Type)
                && SymbolEqualityComparer.Default.Equals(variable.Symbol.ContainingSymbol, self),
            Microsoft.CodeAnalysis.Operations.ILocalReferenceOperation local =>
                local.Local.RefKind == RefKind.None && IsPureRecursiveScalar(local.Type)
                && SymbolEqualityComparer.Default.Equals(local.Local.ContainingSymbol, self),
            Microsoft.CodeAnalysis.Operations.IParameterReferenceOperation parameter =>
                parameter.Parameter.RefKind == RefKind.None && IsPureRecursiveScalar(parameter.Type)
                && SymbolEqualityComparer.Default.Equals(parameter.Parameter.ContainingSymbol, self),
            Microsoft.CodeAnalysis.Operations.ILiteralOperation => IsPureRecursiveScalar(operation.Type),
            Microsoft.CodeAnalysis.Operations.IBinaryOperation binary =>
                binary.OperatorMethod == null && IsPureRecursiveScalar(binary.Type),
            Microsoft.CodeAnalysis.Operations.IUnaryOperation unary =>
                unary.OperatorMethod == null && IsPureRecursiveScalar(unary.Type),
            Microsoft.CodeAnalysis.Operations.IConversionOperation conversion =>
                conversion.OperatorMethod == null && conversion.Conversion.Exists
                && !conversion.Conversion.IsUserDefined && IsPureRecursiveScalar(conversion.Type),
            Microsoft.CodeAnalysis.Operations.IInvocationOperation invocation =>
                SymbolEqualityComparer.Default.Equals(invocation.TargetMethod, self),
            Microsoft.CodeAnalysis.Operations.IArgumentOperation argument =>
                argument.Parameter is { RefKind: RefKind.None }
                && !argument.InConversion.IsUserDefined && !argument.OutConversion.IsUserDefined,
            _ => false
        };
        return allowed && operation.ChildOperations.All(child => IsPureRecursiveOperation(child, self));
    }

    private bool HasOnlySamePointCalls(LocalFunctionStatementSyntax local, IMethodSymbol symbol, out bool selfRecursive)
    {
        selfRecursive = false;
        var body = (BlockSyntax)local.Parent!;
        var hasCall = false;
        foreach (var use in body.DescendantNodes().OfType<IdentifierNameSyntax>()
                     .Where(name => name.Identifier.ValueText == local.Identifier.ValueText
                         && !IsQualifiedMemberName(name) && name.Parent is not NameColonSyntax))
        {
            var resolved = _semanticModel!.GetSymbolInfo(use).Symbol;
            if (resolved == null)
                return false;
            if (!SymbolEqualityComparer.Default.Equals(resolved, symbol))
                continue;
            if (use.Parent is not InvocationExpressionSyntax invocation || invocation.Expression != use
                || invocation.ArgumentList.Arguments.Any(argument => argument.NameColon != null)
                || use.Ancestors().TakeWhile(node => node != body)
                    .Any(node => node is AnonymousFunctionExpressionSyntax
                        || node is LocalFunctionStatementSyntax nested && nested != local))
                return false;
            if (local.Span.Contains(use.Span))
                selfRecursive = true;
            else
            {
                if (use.SpanStart < local.Span.End)
                    return false;
                hasCall = true;
            }
        }
        return hasCall;
    }

    /// <summary>Whether a local function uses an enclosing local or parameter, or
    /// <c>this</c>/<c>base</c> (also implicitly). Unknown counts as capturing.</summary>
    private bool CapturesEnclosingState(LocalFunctionStatementSyntax local, bool checkStatic = false)
    {
        if (!checkStatic && local.Modifiers.Any(SyntaxKind.StaticKeyword))
            return false; // C# already rejects any capture by a static local function
        if (_semanticModel == null || !ReferenceEquals(local.SyntaxTree, _semanticModel.SyntaxTree)
            || _semanticModel.GetDeclaredSymbol(local) is not { } self)
            return true;
        foreach (var node in local.DescendantNodes())
        {
            if (node is ThisExpressionSyntax or BaseExpressionSyntax)
                return true;
            if (node is not SimpleNameSyntax name || name.Parent is NameColonSyntax)
                continue;
            var symbol = _semanticModel.GetSymbolInfo(name).Symbol;
            if (symbol == null)
            {
                // Unresolved (e.g. declared in another partial file): may be state.
                if (IsQualifiedMemberName(name)
                    || name is IdentifierNameSyntax { Identifier.ValueText: "nameof" })
                    continue;
                return true;
            }
            if (symbol is ILocalSymbol or IParameterSymbol)
            {
                var owner = symbol.ContainingSymbol;
                while (owner != null && !SymbolEqualityComparer.Default.Equals(owner, self))
                    owner = owner.ContainingSymbol as IMethodSymbol;
                if (owner == null)
                    return true;
            }
            else if (symbol is IFieldSymbol or IPropertySymbol or IEventSymbol
                         or IMethodSymbol { MethodKind: MethodKind.Ordinary }
                     && !symbol.IsStatic
                     && !IsQualifiedMemberName(name))
            {
                return true; // an implicit `this.` member access
            }
        }
        return false;
    }

    private static bool IsQualifiedMemberName(SimpleNameSyntax identifier) =>
        identifier.Parent switch
        {
            MemberAccessExpressionSyntax access => access.Name == identifier,
            MemberBindingExpressionSyntax => true,
            AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } assignment
                => assignment.Left == identifier,
            _ => false,
        };

    private IReadOnlyList<StatementNode> ConvertLocalFunction(LocalFunctionStatementSyntax local)
    {
        if (!IsNativeLocalFunction(local, out var selfRecursive))
            throw EscalateExpression(local, "local-function");
        var savedReassigned = _reassignedVariables;
        var savedPending = _pendingStatements.ToList();
        _pendingStatements.Clear();
        _reassignedVariables = CollectReassignedVariables(local);
        try
        {
            var parameters = ConvertParameters(local.ParameterList)
                .Select(parameter => new LambdaParameterNode(parameter.Span, parameter.Name, parameter.TypeName))
                .ToArray();
            var returnType = MapDeclarationType(local.ReturnType);
            var parameterTypes = parameters.Select(parameter => parameter.TypeName!).ToList();
            var delegateType = returnType == "void"
                ? parameterTypes.Count == 0 ? "System.Action" : $"System.Action<{string.Join(",", parameterTypes)}>"
                : $"System.Func<{string.Join(",", parameterTypes.Append(returnType))}>";
            ExpressionNode? expression = null;
            IReadOnlyList<StatementNode>? statements = null;
            if (local.ExpressionBody != null && returnType != "void")
            {
                expression = ConvertExpression(local.ExpressionBody.Expression);
                if (EmitterMayHoist(expression))
                {
                    var valueName = _context.GenerateId("_localResult");
                    _pendingStatements.Add(new BindStatementNode(expression.Span, valueName, returnType,
                        isMutable: false, expression, new AttributeCollection()));
                    expression = new ReferenceNode(expression.Span, valueName, isVerbatim: true);
                }
                if (_pendingStatements.Count > 0)
                {
                    statements = _pendingStatements.Append<StatementNode>(
                        new ReturnStatementNode(expression.Span, expression)).ToList();
                    expression = null;
                }
            }
            else if (local.ExpressionBody != null)
            {
                var statement = ConvertExpressionToStatement(local.ExpressionBody.Expression, GetTextSpan(local.ExpressionBody));
                statements = _pendingStatements.ToList();
                if (statement != null)
                    statements = statements.Append(statement).ToList();
            }
            else
            {
                statements = ConvertMethodBody(local.Body, null);
            }
            var lambda = new LambdaExpressionNode(GetTextSpan(local), _context.GenerateId("lam"),
                parameters, effects: null, isAsync: false, expression, statements,
                new AttributeCollection(), isStatic: !selfRecursive);
            var span = GetTextSpan(local);
            var name = local.Identifier.ValueText;
            if (selfRecursive)
            {
                return
                [
                    new BindStatementNode(span, name, delegateType, isMutable: true,
                        initializer: null, new AttributeCollection(),
                        row: new EffectsNode(span, new Dictionary<string, string>())),
                    new AssignmentStatementNode(span, new ReferenceNode(span, name, isVerbatim: true), lambda)
                ];
            }
            return [new BindStatementNode(span, name, delegateType,
                isMutable: false, lambda, new AttributeCollection())];
        }
        finally
        {
            _reassignedVariables = savedReassigned;
            _pendingStatements.Clear();
            _pendingStatements.AddRange(savedPending);
        }
    }

    private IReadOnlyList<StatementNode> ConvertMethodBody(BlockSyntax? body, ArrowExpressionClauseSyntax? expressionBody)
        => WithBodyReassignments((SyntaxNode?)body ?? expressionBody, () => ConvertMethodBodyCore(body, expressionBody));

    private IReadOnlyList<StatementNode> ConvertMethodBodyCore(BlockSyntax? body, ArrowExpressionClauseSyntax? expressionBody)
    {
        if (body != null)
        {
            return ConvertBlock(body);
        }
        else if (expressionBody != null)
        {
            var result = new List<StatementNode>();

            // Check if expression body is an assignment (e.g., void Method() => _field = value)
            if (expressionBody.Expression is AssignmentExpressionSyntax exprAssign)
            {
                if (IsTupleAssignment(exprAssign))
                {
                    if (expressionBody.Parent is OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax
                        || expressionBody.Parent is MethodDeclarationSyntax method
                            && method.ReturnType.ToString() != "void"
                        || expressionBody.Parent is LocalFunctionStatementSyntax localFunction
                            && localFunction.ReturnType.ToString() != "void")
                        throw EscalateExpression(exprAssign, "tuple-deconstruction");
                    return [ConvertTupleAssignmentStatement(exprAssign, GetTextSpan(expressionBody))];
                }
                if (!exprAssign.IsKind(SyntaxKind.SimpleAssignmentExpression))
                {
                    // `=> Log += s` keeps its operator (it became `Log = s`; #847).
                    var compound = ConvertExpressionToStatement(exprAssign, GetTextSpan(expressionBody));
                    FlushPendingStatements(result);
                    if (compound != null)
                        result.Add(compound);
                    return result;
                }
                var target = ConvertExpression(exprAssign.Left);
                var value = ConvertExpression(exprAssign.Right);
                FlushPendingStatements(result);
                result.Add(new AssignmentStatementNode(GetTextSpan(expressionBody), target, value));
                return result;
            }

            var expr = ConvertExpression(expressionBody.Expression);
            FlushPendingStatements(result);
            result.Add(new ReturnStatementNode(GetTextSpan(expressionBody), expr));
            return result;
        }
        return Array.Empty<StatementNode>();
    }

    private void AssociateTypeNamespace(TypeDefinitionNode node)
        => AssociateTypeNamespace(
            node,
            GetCurrentNamespaceIdentity(),
            GetCurrentNamespaceScopeId(),
            containingIdentity: null);

    private static void AssociateTypeNamespace(
        TypeDefinitionNode node,
        string namespaceIdentity,
        string namespaceScopeId,
        string? containingIdentity)
    {
        var arity = node switch
        {
            ClassDefinitionNode cls => cls.TypeParameters.Count,
            InterfaceDefinitionNode iface => iface.TypeParameters.Count,
            _ => 0
        };
        var suffix = arity > 0 ? $"`{arity}" : "";
        var identity = containingIdentity != null
            ? $"{containingIdentity}+{node.Name}{suffix}"
            : $"global::{(string.IsNullOrEmpty(namespaceIdentity) ? "" : namespaceIdentity + ".")}{node.Name}{suffix}";
        AssociateNamespace(node, namespaceIdentity, namespaceScopeId, identity);

        if (node is not ClassDefinitionNode classNode)
            return;

        foreach (var nested in classNode.NestedClasses)
            AssociateTypeNamespace(nested, namespaceIdentity, namespaceScopeId, identity);
        foreach (var nested in classNode.NestedInterfaces)
            AssociateTypeNamespace(nested, namespaceIdentity, namespaceScopeId, identity);
        foreach (var nested in classNode.NestedEnums)
            AssociateTypeNamespace(nested, namespaceIdentity, namespaceScopeId, identity);
        foreach (var nested in classNode.NestedDelegates)
            AssociateTypeNamespace(nested, namespaceIdentity, namespaceScopeId, identity);
    }

    private static void AssociateNamespace(
        AstNode node,
        string namespaceIdentity,
        string namespaceScopeId,
        string? symbolIdentity = null)
    {
        node.NamespaceIdentity = namespaceIdentity;
        node.NamespaceScopeId = namespaceScopeId;
        node.FullyQualifiedSymbolIdentity = symbolIdentity;
    }

    private string GetCurrentNamespaceIdentity()
        => _context.CurrentNamespace
           ?? "";

    private string GetCurrentNamespaceScopeId()
        => _context.CurrentNamespaceScopeId
           ?? "";

    private void NormalizeNamespaceMetadata()
    {
        foreach (var block in _typePreprocessorBlocks)
        {
            var scope = _namespaceScopes
                .Where(candidate =>
                    block.Span.Start >= candidate.Span.Start
                    && (candidate.IsFileScoped || block.Span.End <= candidate.Span.End))
                .OrderBy(candidate => candidate.Span.Length)
                .FirstOrDefault();
            if (scope == null)
            {
                if (ContainsConditionalTypes(block))
                {
                    AssociatePreprocessorNamespace(
                        block,
                        GetCurrentNamespaceIdentity(),
                        GetCurrentNamespaceScopeId());
                }
                continue;
            }
            var namespaceIdentity = scope?.FullName ?? block.NamespaceIdentity ?? "";
            var namespaceScopeId = scope?.Id ?? block.NamespaceScopeId ?? "";
            AssociatePreprocessorNamespace(
                block,
                namespaceIdentity,
                namespaceScopeId);
        }
    }

    private static void AssociatePreprocessorNamespace(
        TypePreprocessorBlockNode block,
        string namespaceIdentity,
        string namespaceScopeId)
    {
        AssociateNamespace(block, namespaceIdentity, namespaceScopeId);
        foreach (var item in block.Items)
        {
            switch (item)
            {
                case TypeDefinitionNode type:
                    AssociateTypeNamespace(
                        type,
                        namespaceIdentity,
                        namespaceScopeId,
                        containingIdentity: null);
                    break;
                case TypePreprocessorBlockNode nested:
                    AssociatePreprocessorNamespace(
                        nested,
                        namespaceIdentity,
                        namespaceScopeId);
                    break;
                case UsingDirectiveNode usingDirective
                    when string.IsNullOrEmpty(namespaceIdentity):
                    usingDirective.NamespaceIdentity = null;
                    usingDirective.NamespaceScopeId = null;
                    break;
                default:
                    AssociateNamespace(item, namespaceIdentity, namespaceScopeId);
                    break;
            }
        }

        if (block.ElseBranch != null)
        {
            AssociatePreprocessorNamespace(
                block.ElseBranch,
                namespaceIdentity,
                namespaceScopeId);
        }
    }

    private static bool ContainsConditionalTypes(TypePreprocessorBlockNode block)
        => block.Classes.Count > 0
           || block.Interfaces.Count > 0
           || block.Enums.Count > 0
           || block.Delegates.Count > 0
           || block.InteropBlocks.Any(interop =>
               !interop.CSharpCode.TrimStart().StartsWith(
                   "#",
                   StringComparison.Ordinal))
           || block.NestedBlocks.Any(ContainsConditionalTypes)
           || block.ElseBranch != null
           && ContainsConditionalTypes(block.ElseBranch);

    /// <summary>
    /// A single branch within a preprocessor region (#if, #elif, or #else).
    /// </summary>
    private sealed class PreprocessorBranch
    {
        /// <summary>The condition for #if/#elif, or null for #else.</summary>
        public string? Condition;
        /// <summary>Disabled text if this branch is inactive, null if active.</summary>
        public string? DisabledText;
        /// <summary>True if this branch contains the parsed (active) statements.</summary>
        public bool IsActive;
    }

    /// <summary>
    /// Represents a preprocessor region extracted from Roslyn trivia.
    /// Contains an ordered list of branches (#if, then #elif(s), then optional #else).
    /// </summary>
    private sealed class PreprocessorRegion
    {
        /// <summary>Start index in block.Statements for active (parsed) statements.</summary>
        public int ActiveStart;
        /// <summary>End index (exclusive) in block.Statements for active statements.</summary>
        public int ActiveEnd;
        /// <summary>Source position of the opening #if directive.</summary>
        public int SourceStart;
        /// <summary>Source position immediately after the matching #endif.</summary>
        public int SourceEnd;
        /// <summary>All branches in order: [0] is #if, [1..n-1] are #elif, last may be #else (Condition==null).</summary>
        public List<PreprocessorBranch> Branches = new();

        /// <summary>The #if condition (shortcut for Branches[0].Condition).</summary>
        public string Condition => Branches.Count > 0 ? Branches[0].Condition ?? "" : "";
    }

    private static bool IsDirectiveInRegion(
        DirectiveTriviaSyntax directive,
        PreprocessorRegion region)
        => directive.SpanStart >= region.SourceStart
            && directive.Span.End <= region.SourceEnd;

    /// <summary>
    /// Extracts preprocessor directive regions (#if/#elif/#else/#endif) from block trivia.
    ///
    /// Roslyn trivia layout depends on which branch is active:
    /// - First branch active (#if defined): #if on statement trivia, inactive branches on close brace
    /// - Middle branch active (#elif defined): #if+disabled+#elif on statement trivia, rest on close brace
    /// - Last branch active (#else, no symbols): #if+disabled+[#elif+disabled]*+#else on statement trivia
    /// - Nothing active (no #else, no symbols): everything on close brace
    /// </summary>
    private static List<PreprocessorRegion> ExtractPreprocessorRegions(BlockSyntax block)
    {
        var regions = new List<PreprocessorRegion>();
        var statements = block.Statements;

        // Scan all statement leading trivia for top-level #if directives
        for (int i = 0; i < statements.Count; i++)
        {
            var leadingTrivia = statements[i].GetLeadingTrivia().ToList();

            // Check if this statement has a #if directive in its trivia
            bool hasIf = leadingTrivia.Any(t => t.IsKind(SyntaxKind.IfDirectiveTrivia));
            if (!hasIf) continue;

            // Collect branches from statement leading trivia
            // These are the inactive branches BEFORE the active branch
            var stmtBranches = new List<PreprocessorBranch>();
            string? ifCondition = null;
            string? currentDisabled = null;
            string? currentCondition = null;
            var currentBranchIsInactive = false;
            int triviaDepth = 0;
            var regionStart = leadingTrivia
                .First(trivia => trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                .SpanStart;
            var regionEnd = block.Span.End;

            foreach (var trivia in leadingTrivia)
            {
                if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                {
                    if (triviaDepth == 0 && ifCondition == null)
                    {
                        if (trivia.GetStructure() is IfDirectiveTriviaSyntax ifDir)
                            ifCondition = ifDir.Condition.ToString();
                        currentCondition = ifCondition;
                        currentDisabled = null;
                    }
                    else
                    {
                        triviaDepth++;
                    }
                }
                else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                {
                    if (triviaDepth > 0) { triviaDepth--; continue; }
                }
                else if (triviaDepth > 0)
                {
                    continue;
                }
                else if (trivia.IsKind(SyntaxKind.ElifDirectiveTrivia) && ifCondition != null)
                {
                    stmtBranches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = currentDisabled,
                        IsActive = false
                    });
                    if (trivia.GetStructure() is ElifDirectiveTriviaSyntax elifDir)
                        currentCondition = elifDir.Condition.ToString();
                    else
                        currentCondition = "ELIF";
                    currentDisabled = null;
                }
                else if (trivia.IsKind(SyntaxKind.ElseDirectiveTrivia) && ifCondition != null)
                {
                    stmtBranches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = currentDisabled,
                        IsActive = false
                    });
                    currentCondition = null; // #else
                    currentDisabled = null;
                }
                else if (trivia.IsKind(SyntaxKind.DisabledTextTrivia) && ifCondition != null && triviaDepth == 0)
                {
                    currentDisabled = trivia.ToString();
                }
            }

            if (ifCondition == null) continue;

            // Find where this region ends: scan forward for matching #endif
            int endIdx = statements.Count;
            int scanDepth = 1;
            for (int j = i; j < statements.Count; j++)
            {
                var jTrivia = j == i ? leadingTrivia : statements[j].GetLeadingTrivia().ToList();
                bool skipFirst = (j == i);
                foreach (var trivia in jTrivia)
                {
                    if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                    {
                        if (skipFirst) { skipFirst = false; continue; }
                        scanDepth++;
                    }
                    else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                    {
                        scanDepth--;
                        if (scanDepth == 0)
                        {
                            endIdx = j;
                            regionEnd = trivia.Span.End;
                            goto foundEnd;
                        }
                    }
                    else if (j != i && scanDepth == 1
                        && trivia.IsKind(SyntaxKind.ElifDirectiveTrivia))
                    {
                        CloseCurrentBranch();
                        currentCondition = trivia.GetStructure()
                            is ElifDirectiveTriviaSyntax elifDirective
                            ? elifDirective.Condition.ToString()
                            : "ELIF";
                        currentDisabled = null;
                        currentBranchIsInactive = true;
                    }
                    else if (j != i && scanDepth == 1
                        && trivia.IsKind(SyntaxKind.ElseDirectiveTrivia))
                    {
                        CloseCurrentBranch();
                        currentCondition = null;
                        currentDisabled = null;
                        currentBranchIsInactive = true;
                    }
                    else if (j != i && scanDepth == 1
                        && trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                    {
                        currentDisabled = (currentDisabled ?? "") + trivia;
                    }
                }
            }

            // Collect branches from close brace trivia (inactive branches AFTER active)
            {
                var closeBraceTrivia = block.CloseBraceToken.LeadingTrivia.ToList();
                int braceDepth = 0;
                foreach (var trivia in closeBraceTrivia)
                {
                    if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                    {
                        braceDepth++;
                    }
                    else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                    {
                        if (braceDepth > 0) { braceDepth--; continue; }
                        scanDepth--;
                        if (scanDepth == 0)
                        {
                            endIdx = statements.Count;
                            regionEnd = trivia.Span.End;
                            break;
                        }
                    }
                    else if (braceDepth > 0)
                    {
                        continue;
                    }
                    else if (trivia.IsKind(SyntaxKind.ElifDirectiveTrivia))
                    {
                        CloseCurrentBranch();
                        if (trivia.GetStructure() is ElifDirectiveTriviaSyntax elifDir)
                            currentCondition = elifDir.Condition.ToString();
                        else
                            currentCondition = "ELIF";
                        currentDisabled = null;
                        currentBranchIsInactive = true;
                    }
                    else if (trivia.IsKind(SyntaxKind.ElseDirectiveTrivia))
                    {
                        CloseCurrentBranch();
                        currentCondition = null;
                        currentDisabled = null;
                        currentBranchIsInactive = true;
                    }
                    else if (trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                    {
                        currentDisabled = (currentDisabled ?? "") + trivia;
                    }
                }
            }
            foundEnd:

            // The last accumulated branch is the active one (the parsed statements)
            // unless we already added it when processing close brace #elif/#else
            bool activeAlreadyAdded = stmtBranches.Any(b => b.IsActive);
            if (endIdx == i && !activeAlreadyAdded)
            {
                stmtBranches.Add(new PreprocessorBranch
                {
                    Condition = currentCondition,
                    DisabledText = currentDisabled ?? "",
                    IsActive = false
                });
            }
            else if (!activeAlreadyAdded)
            {
                stmtBranches.Add(new PreprocessorBranch
                {
                    Condition = currentCondition,
                    DisabledText = null,
                    IsActive = true
                });
            }
            else if (currentBranchIsInactive)
            {
                // There's a trailing disabled branch after the active one
                stmtBranches.Add(new PreprocessorBranch
                {
                    Condition = currentCondition,
                    DisabledText = currentDisabled,
                    IsActive = false
                });
            }

            regions.Add(new PreprocessorRegion
            {
                ActiveStart = i,
                ActiveEnd = endIdx,
                SourceStart = regionStart,
                SourceEnd = regionEnd,
                Branches = stmtBranches
            });

            void CloseCurrentBranch()
            {
                if (!stmtBranches.Any(branch => branch.IsActive))
                {
                    stmtBranches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = null,
                        IsActive = true
                    });
                }
                else
                {
                    stmtBranches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = currentDisabled ?? "",
                        IsActive = false
                    });
                }
            }

            // Advance past the region. Use Math.Max to prevent infinite loops
            // when endIdx == i (zero-width regions from adjacent #if blocks).
            i = Math.Max(i, endIdx - 1);
        }

        // Check close brace for #if with no parsed statements (everything disabled)
        {
            var closeBraceTrivia = block.CloseBraceToken.LeadingTrivia.ToList();
            string? ifCondition = null;
            string? currentCond = null;
            string? currentDis = null;
            var branches = new List<PreprocessorBranch>();
            int braceDepth = 0;
            var regionStart = 0;
            var regionEnd = block.Span.End;

            foreach (var trivia in closeBraceTrivia)
            {
                if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                {
                    if (braceDepth == 0 && ifCondition == null)
                    {
                        if (trivia.GetStructure() is IfDirectiveTriviaSyntax ifDir)
                            ifCondition = ifDir.Condition.ToString();
                        currentCond = ifCondition;
                        currentDis = null;
                        regionStart = trivia.SpanStart;
                    }
                    braceDepth++;
                }
                else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                {
                    braceDepth--;
                    if (braceDepth == 0 && ifCondition != null)
                    {
                        regionEnd = trivia.Span.End;
                        branches.Add(new PreprocessorBranch
                        {
                            Condition = currentCond,
                            DisabledText = currentDis,
                            IsActive = false
                        });
                        regions.Add(new PreprocessorRegion
                        {
                            ActiveStart = statements.Count,
                            ActiveEnd = statements.Count,
                            SourceStart = regionStart,
                            SourceEnd = regionEnd,
                            Branches = branches
                        });
                        ifCondition = null;
                        branches = new List<PreprocessorBranch>();
                    }
                }
                else if (braceDepth != 1 || ifCondition == null)
                {
                    continue;
                }
                else if (trivia.IsKind(SyntaxKind.ElifDirectiveTrivia))
                {
                    branches.Add(new PreprocessorBranch
                    {
                        Condition = currentCond,
                        DisabledText = currentDis,
                        IsActive = false
                    });
                    if (trivia.GetStructure() is ElifDirectiveTriviaSyntax elifDir)
                        currentCond = elifDir.Condition.ToString();
                    else
                        currentCond = "ELIF";
                    currentDis = null;
                }
                else if (trivia.IsKind(SyntaxKind.ElseDirectiveTrivia))
                {
                    branches.Add(new PreprocessorBranch
                    {
                        Condition = currentCond,
                        DisabledText = currentDis,
                        IsActive = false
                    });
                    currentCond = null;
                    currentDis = null;
                }
                else if (trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                {
                    currentDis = trivia.ToString();
                }
                else if (trivia.GetStructure() is DirectiveTriviaSyntax directive
                    && IsPreservedCompilerDirective(directive)
                    && !directive.IsActive)
                {
                    currentDis = (currentDis ?? "") + directive.ToFullString();
                }
            }
        }

        PopulateInactiveBranchText(block, regions);
        return regions;
    }

    /// <summary>
    /// Preserves disabled text verbatim. Inactive source is intentionally never
    /// reparsed into a partial AST because malformed or unsupported remainder must
    /// survive lossless conversion byte-for-byte within its conditional scope.
    /// </summary>
    private List<StatementNode> ConvertDisabledText(string disabledText)
    {
        if (string.IsNullOrEmpty(disabledText))
            return [];
        return [PreserveRawStatement(
            TextSpan.Empty, disabledText,
            "preprocessor-disabled",
            $"Inactive statement branch preserved verbatim: {TruncateForMessage(disabledText.Trim())}")];
    }

    /// <summary>
    /// Builds a (potentially nested) PreprocessorDirectiveNode from an ordered list of branches.
    /// For #if/#elif/#else, #elif branches are represented as nested §PP in the else body:
    /// #if A / #elif B / #else → §PP{A} body §PPE §PP{B} body §PPE else §/PP{B} §/PP{A}
    /// </summary>
    private PreprocessorDirectiveNode BuildPreprocessorNode(
        TextSpan span,
        List<PreprocessorBranch> branches,
        List<StatementNode> activeStatements)
    {
        if (branches.Count == 0)
        {
            // Shouldn't happen, but safety
            return new PreprocessorDirectiveNode(span, "UNKNOWN", activeStatements, null);
        }

        // Convert each branch's body
        var convertedBodies = new List<(string? condition, List<StatementNode> body)>();
        foreach (var branch in branches)
        {
            if (branch.IsActive)
            {
                convertedBodies.Add((branch.Condition, activeStatements));
            }
            else if (branch.DisabledText != null)
            {
                convertedBodies.Add((branch.Condition, ConvertDisabledText(branch.DisabledText)));
            }
            else
            {
                convertedBodies.Add((branch.Condition, new List<StatementNode>()));
            }
        }

        // Build nested structure from right to left:
        // Start with the last branch and work backwards, nesting each #elif as §PP in the else
        List<StatementNode>? currentElse = null;

        for (int idx = convertedBodies.Count - 1; idx >= 1; idx--)
        {
            var (condition, body) = convertedBodies[idx];
            if (condition == null)
            {
                // #else branch — becomes the innermost else
                currentElse = body;
            }
            else
            {
                // #elif branch — wrap in a new PreprocessorDirectiveNode
                var elifNode = new PreprocessorDirectiveNode(span, condition, body, currentElse);
                currentElse = new List<StatementNode> { elifNode };
            }
        }

        // Build the outermost #if node
        var (ifCondition, ifBody) = convertedBodies[0];
        return new PreprocessorDirectiveNode(span, ifCondition ?? "IF", ifBody, currentElse);
    }

    /// <summary>
    /// Extracts preprocessor regions from member-level trivia on a type declaration.
    /// Adapts the same logic as ExtractPreprocessorRegions(BlockSyntax) but for type members.
    /// </summary>
    private static List<PreprocessorRegion> ExtractMemberPreprocessorRegions(TypeDeclarationSyntax typeDecl)
    {
        var regions = new List<PreprocessorRegion>();
        var members = typeDecl.Members;

        for (int i = 0; i < members.Count; i++)
        {
            var leadingTrivia = members[i].GetLeadingTrivia().ToList();

            bool hasIf = leadingTrivia.Any(t => t.IsKind(SyntaxKind.IfDirectiveTrivia));
            if (!hasIf) continue;

            var stmtBranches = new List<PreprocessorBranch>();
            string? ifCondition = null;
            string? currentDisabled = null;
            string? currentCondition = null;
            var currentBranchIsInactive = false;
            int triviaDepth = 0;
            var regionStart = leadingTrivia
                .First(trivia => trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                .SpanStart;
            var regionEnd = typeDecl.Span.End;

            foreach (var trivia in leadingTrivia)
            {
                if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                {
                    if (triviaDepth == 0 && ifCondition == null)
                    {
                        if (trivia.GetStructure() is IfDirectiveTriviaSyntax ifDir)
                            ifCondition = ifDir.Condition.ToString();
                        currentCondition = ifCondition;
                        currentDisabled = null;
                    }
                    else
                    {
                        triviaDepth++;
                    }
                }
                else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                {
                    if (triviaDepth > 0) { triviaDepth--; continue; }
                }
                else if (triviaDepth > 0)
                {
                    continue;
                }
                else if (trivia.IsKind(SyntaxKind.ElifDirectiveTrivia) && ifCondition != null)
                {
                    stmtBranches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = currentDisabled,
                        IsActive = false
                    });
                    if (trivia.GetStructure() is ElifDirectiveTriviaSyntax elifDir)
                        currentCondition = elifDir.Condition.ToString();
                    else
                        currentCondition = "ELIF";
                    currentDisabled = null;
                }
                else if (trivia.IsKind(SyntaxKind.ElseDirectiveTrivia) && ifCondition != null)
                {
                    stmtBranches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = currentDisabled,
                        IsActive = false
                    });
                    currentCondition = null;
                    currentDisabled = null;
                }
                else if (trivia.IsKind(SyntaxKind.DisabledTextTrivia) && ifCondition != null && triviaDepth == 0)
                {
                    currentDisabled = trivia.ToString();
                }
            }

            if (ifCondition == null) continue;

            // Find where this region ends
            int endIdx = members.Count;
            int scanDepth = 1;
            for (int j = i; j < members.Count; j++)
            {
                var jTrivia = j == i ? leadingTrivia : members[j].GetLeadingTrivia().ToList();
                bool skipFirst = (j == i);
                foreach (var trivia in jTrivia)
                {
                    if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                    {
                        if (skipFirst) { skipFirst = false; continue; }
                        scanDepth++;
                    }
                    else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                    {
                        scanDepth--;
                        if (scanDepth == 0)
                        {
                            endIdx = j;
                            regionEnd = trivia.Span.End;
                            goto memberFoundEnd;
                        }
                    }
                    else if (j != i && scanDepth == 1
                        && trivia.IsKind(SyntaxKind.ElifDirectiveTrivia))
                    {
                        CloseCurrentBranch();
                        currentCondition = trivia.GetStructure()
                            is ElifDirectiveTriviaSyntax elifDirective
                            ? elifDirective.Condition.ToString()
                            : "ELIF";
                        currentDisabled = null;
                        currentBranchIsInactive = true;
                    }
                    else if (j != i && scanDepth == 1
                        && trivia.IsKind(SyntaxKind.ElseDirectiveTrivia))
                    {
                        CloseCurrentBranch();
                        currentCondition = null;
                        currentDisabled = null;
                        currentBranchIsInactive = true;
                    }
                    else if (j != i && scanDepth == 1
                        && trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                    {
                        currentDisabled = (currentDisabled ?? "") + trivia;
                    }
                }
            }

            // Check close brace trivia
            {
                var closeBraceTrivia = typeDecl.CloseBraceToken.LeadingTrivia.ToList();
                int braceDepth = 0;
                foreach (var trivia in closeBraceTrivia)
                {
                    if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                    {
                        braceDepth++;
                    }
                    else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                    {
                        if (braceDepth > 0) { braceDepth--; continue; }
                        scanDepth--;
                        if (scanDepth == 0)
                        {
                            endIdx = members.Count;
                            regionEnd = trivia.Span.End;
                            break;
                        }
                    }
                    else if (braceDepth > 0)
                    {
                        continue;
                    }
                    else if (trivia.IsKind(SyntaxKind.ElifDirectiveTrivia))
                    {
                        CloseCurrentBranch();
                        if (trivia.GetStructure() is ElifDirectiveTriviaSyntax elifDir)
                            currentCondition = elifDir.Condition.ToString();
                        else
                            currentCondition = "ELIF";
                        currentDisabled = null;
                        currentBranchIsInactive = true;
                    }
                    else if (trivia.IsKind(SyntaxKind.ElseDirectiveTrivia))
                    {
                        CloseCurrentBranch();
                        currentCondition = null;
                        currentDisabled = null;
                        currentBranchIsInactive = true;
                    }
                    else if (trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                    {
                        currentDisabled = (currentDisabled ?? "") + trivia;
                    }
                }
            }
            memberFoundEnd:

            // If there's accumulated disabled text that hasn't been added as a branch
            // (no #elif/#else transition happened), add it now
            if (endIdx == i && stmtBranches.Count == 0)
            {
                stmtBranches.Add(new PreprocessorBranch
                {
                    Condition = currentCondition,
                    DisabledText = currentDisabled ?? "",
                    IsActive = false
                });
            }
            else
            {
                bool activeAlreadyAdded = stmtBranches.Any(b => b.IsActive);
                if (!activeAlreadyAdded)
                {
                    stmtBranches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = null,
                        IsActive = true
                    });
                }
                else if (currentBranchIsInactive)
                {
                    stmtBranches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = currentDisabled,
                        IsActive = false
                    });
                }
            }

            regions.Add(new PreprocessorRegion
            {
                ActiveStart = i,
                ActiveEnd = endIdx,
                SourceStart = regionStart,
                SourceEnd = regionEnd,
                Branches = stmtBranches
            });

            void CloseCurrentBranch()
            {
                if (!stmtBranches.Any(branch => branch.IsActive))
                {
                    stmtBranches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = null,
                        IsActive = true
                    });
                }
                else
                {
                    stmtBranches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = currentDisabled ?? "",
                        IsActive = false
                    });
                }
            }

            // Advance past the region; when endIdx == i (no active members), stay at i
            // so the for loop increment advances to i+1
            i = Math.Max(i, endIdx - 1);
        }

        // Check close brace for #if with no parsed members (everything disabled)
        {
            var closeBraceTrivia = typeDecl.CloseBraceToken.LeadingTrivia.ToList();
            string? ifCondition = null;
            string? currentCond = null;
            string? currentDis = null;
            var branches = new List<PreprocessorBranch>();
            int braceDepth = 0;
            var regionStart = 0;
            var regionEnd = typeDecl.Span.End;

            foreach (var trivia in closeBraceTrivia)
            {
                if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                {
                    if (braceDepth == 0 && ifCondition == null)
                    {
                        if (trivia.GetStructure() is IfDirectiveTriviaSyntax ifDir)
                            ifCondition = ifDir.Condition.ToString();
                        currentCond = ifCondition;
                        currentDis = null;
                        regionStart = trivia.SpanStart;
                    }
                    braceDepth++;
                }
                else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                {
                    braceDepth--;
                    if (braceDepth == 0 && ifCondition != null)
                    {
                        regionEnd = trivia.Span.End;
                        branches.Add(new PreprocessorBranch
                        {
                            Condition = currentCond,
                            DisabledText = currentDis,
                            IsActive = false
                        });
                        regions.Add(new PreprocessorRegion
                        {
                            ActiveStart = members.Count,
                            ActiveEnd = members.Count,
                            SourceStart = regionStart,
                            SourceEnd = regionEnd,
                            Branches = branches
                        });
                        ifCondition = null;
                        branches = new List<PreprocessorBranch>();
                    }
                }
                else if (braceDepth != 1 || ifCondition == null)
                {
                    continue;
                }
                else if (trivia.IsKind(SyntaxKind.ElifDirectiveTrivia))
                {
                    branches.Add(new PreprocessorBranch
                    {
                        Condition = currentCond,
                        DisabledText = currentDis,
                        IsActive = false
                    });
                    if (trivia.GetStructure() is ElifDirectiveTriviaSyntax elifDir)
                        currentCond = elifDir.Condition.ToString();
                    else
                        currentCond = "ELIF";
                    currentDis = null;
                }
                else if (trivia.IsKind(SyntaxKind.ElseDirectiveTrivia))
                {
                    branches.Add(new PreprocessorBranch
                    {
                        Condition = currentCond,
                        DisabledText = currentDis,
                        IsActive = false
                    });
                    currentCond = null;
                    currentDis = null;
                }
                else if (trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                {
                    currentDis = trivia.ToString();
                }
                else if (trivia.GetStructure() is DirectiveTriviaSyntax directive
                    && IsPreservedCompilerDirective(directive)
                    && !directive.IsActive)
                {
                    currentDis = (currentDis ?? "") + directive.ToFullString();
                }
            }
        }

        PopulateInactiveBranchText(typeDecl, regions);
        return regions;
    }

    private static void PopulateInactiveBranchText(
        SyntaxNode scope,
        IReadOnlyList<PreprocessorRegion> regions)
    {
        var source = scope.SyntaxTree.GetText();
        var conditionalDirectives = scope.SyntaxTree.GetRoot()
            .DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.HasStructure)
            .Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>()
            .Where(directive => directive is IfDirectiveTriviaSyntax
                or ElifDirectiveTriviaSyntax
                or ElseDirectiveTriviaSyntax
                or EndIfDirectiveTriviaSyntax)
            .OrderBy(directive => directive.SpanStart)
            .ToList();

        foreach (var region in regions)
        {
            var segments = new List<(int Start, int End)>();
            var depth = 0;
            var contentStart = region.SourceStart;
            foreach (var directive in conditionalDirectives.Where(directive =>
                         directive.SpanStart >= region.SourceStart
                         && directive.Span.End <= region.SourceEnd))
            {
                var line = source.Lines.GetLineFromPosition(directive.SpanStart);
                switch (directive)
                {
                    case IfDirectiveTriviaSyntax:
                        depth++;
                        if (depth == 1)
                            contentStart = line.EndIncludingLineBreak;
                        break;
                    case ElifDirectiveTriviaSyntax or ElseDirectiveTriviaSyntax
                        when depth == 1:
                        segments.Add((contentStart, line.Start));
                        contentStart = line.EndIncludingLineBreak;
                        break;
                    case EndIfDirectiveTriviaSyntax when depth == 1:
                        segments.Add((contentStart, line.Start));
                        depth--;
                        break;
                    case EndIfDirectiveTriviaSyntax:
                        depth--;
                        break;
                }
            }

            for (var index = 0;
                 index < region.Branches.Count && index < segments.Count;
                 index++)
            {
                if (region.Branches[index].IsActive)
                    continue;
                var segment = segments[index];
                region.Branches[index].DisabledText = source.ToString(
                    Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                        segment.Start,
                        segment.End));
            }
        }
    }

    private static void EnsureInactiveCompilerDirectives(
        SyntaxTree tree,
        IReadOnlyList<PreprocessorRegion> regions,
        IReadOnlyList<DirectiveTriviaSyntax> compilerDirectives)
    {
        var conditionalDirectives = tree.GetRoot()
            .DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.HasStructure)
            .Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>()
            .Where(directive => directive is IfDirectiveTriviaSyntax
                or ElifDirectiveTriviaSyntax
                or ElseDirectiveTriviaSyntax
                or EndIfDirectiveTriviaSyntax)
            .OrderBy(directive => directive.SpanStart)
            .ToList();

        foreach (var region in regions)
        {
            var branchStarts = new List<int>();
            var depth = 0;
            foreach (var directive in conditionalDirectives.Where(directive =>
                         directive.SpanStart >= region.SourceStart
                         && directive.Span.End <= region.SourceEnd))
            {
                switch (directive)
                {
                    case IfDirectiveTriviaSyntax:
                        depth++;
                        if (depth == 1)
                            branchStarts.Add(directive.Span.End);
                        break;
                    case ElifDirectiveTriviaSyntax or ElseDirectiveTriviaSyntax
                        when depth == 1:
                        branchStarts.Add(directive.Span.End);
                        break;
                    case EndIfDirectiveTriviaSyntax:
                        depth--;
                        break;
                }
            }

            foreach (var directive in compilerDirectives.Where(directive =>
                         IsDirectiveInRegion(directive, region)))
            {
                var branchIndex = branchStarts.FindLastIndex(
                    start => start <= directive.SpanStart);
                if (branchIndex < 0 || branchIndex >= region.Branches.Count)
                    continue;
                var branch = region.Branches[branchIndex];
                if (branch.IsActive)
                    continue;
                var text = directive.ToFullString();
                if (branch.DisabledText?.Contains(text, StringComparison.Ordinal) == true)
                    continue;
                branch.DisabledText = (branch.DisabledText ?? "") + text;
            }
        }
    }

    /// <summary>
    /// Preserves disabled member text verbatim. Inactive source is never reparsed
    /// into a lossy subset.
    /// </summary>
    private (List<ClassFieldNode> fields, List<PropertyNode> properties, List<IndexerNode> indexers,
             List<ConstructorNode> constructors,
             List<MethodNode> methods, List<EventDefinitionNode> events, List<OperatorOverloadNode> operatorOverloads,
             List<CSharpInteropBlockNode> interopBlocks, List<AstNode> items)
        ConvertDisabledMemberText(string disabledText)
    {
        var fields = new List<ClassFieldNode>();
        var properties = new List<PropertyNode>();
        var indexers = new List<IndexerNode>();
        var constructors = new List<ConstructorNode>();
        var methods = new List<MethodNode>();
        var events = new List<EventDefinitionNode>();
        var operatorOverloads = new List<OperatorOverloadNode>();
        var interopBlocks = new List<CSharpInteropBlockNode>();
        var items = new List<AstNode>();

        if (!string.IsNullOrEmpty(disabledText))
        {
            var interop = new CSharpInteropBlockNode(
                TextSpan.Empty,
                disabledText,
                "preprocessor-disabled",
                "Disabled preprocessor member text preserved verbatim",
                InteropMemberKind.Other);
            _context.RecordLoss(ConversionLossKind.InteropPreserved, "preprocessor-disabled",
                $"Disabled #if branch text preserved as §CSHARP interop: {TruncateForMessage(disabledText.Trim())}");
            interopBlocks.Add(interop);
            items.Add(interop);
        }

        return (fields, properties, indexers, constructors, methods, events,
            operatorOverloads, interopBlocks, items);
    }

    private void ConvertClassMemberIntoPreprocessor(
        MemberDeclarationSyntax member,
        List<ClassFieldNode> fields,
        List<PropertyNode> properties,
        List<IndexerNode> indexers,
        List<ConstructorNode> constructors,
        List<MethodNode> methods,
        List<EventDefinitionNode> events,
        List<OperatorOverloadNode> operatorOverloads,
        List<CSharpInteropBlockNode> interopBlocks,
        List<AstNode> items,
        string interopFeature = "preprocessor-member")
    {
        if (member is RecordDeclarationSyntax record)
        {
            var recordInterop = CreateInteropBlock(
                record,
                "record-nested-declaration",
                InteropMemberKind.Class);
            interopBlocks.Add(recordInterop);
            items.Add(recordInterop);
            return;
        }
        if (_conditionalInteropMemberStarts.Contains(member.SpanStart)
            || _conditionalInteropTypeStarts.Contains(member.SpanStart))
        {
            var conditionalInterop = CreateInteropBlock(
                member,
                "conditional-unmodeled-placement",
                GetInteropMemberKind(member));
            interopBlocks.Add(conditionalInterop);
            items.Add(conditionalInterop);
            return;
        }
        if (member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
        {
            var nestedInterop = CreateInteropBlock(
                member,
                interopFeature,
                InteropMemberKind.Class);
            interopBlocks.Add(nestedInterop);
            items.Add(nestedInterop);
            return;
        }

        var fieldCount = fields.Count;
        var propertyCount = properties.Count;
        var indexerCount = indexers.Count;
        var constructorCount = constructors.Count;
        var methodCount = methods.Count;
        var eventCount = events.Count;
        var operatorCount = operatorOverloads.Count;
        try
        {
            ConvertClassMember(
                member, fields, properties, constructors, methods, events,
                operatorOverloads, indexers);
            items.AddRange(fields.Skip(fieldCount));
            items.AddRange(properties.Skip(propertyCount));
            items.AddRange(indexers.Skip(indexerCount));
            items.AddRange(constructors.Skip(constructorCount));
            items.AddRange(methods.Skip(methodCount));
            items.AddRange(events.Skip(eventCount));
            items.AddRange(operatorOverloads.Skip(operatorCount));
        }
        catch (Exception ex)
        {
            var interop = CreateInteropBlock(
                member,
                GetRequiredCapabilityFeature(ex) ?? interopFeature,
                GetInteropMemberKind(member));
            interopBlocks.Add(interop);
            items.Add(interop);
        }
    }

    private static InteropMemberKind GetInteropMemberKind(
        MemberDeclarationSyntax member)
        => member switch
        {
            MethodDeclarationSyntax => InteropMemberKind.Method,
            PropertyDeclarationSyntax or IndexerDeclarationSyntax =>
                InteropMemberKind.Property,
            FieldDeclarationSyntax => InteropMemberKind.Field,
            ConstructorDeclarationSyntax => InteropMemberKind.Constructor,
            EventFieldDeclarationSyntax or EventDeclarationSyntax =>
                InteropMemberKind.Event,
            BaseTypeDeclarationSyntax => InteropMemberKind.Class,
            _ => InteropMemberKind.Other
        };

    /// <summary>
    /// #1139: Calor has no iterator accessor (<c>§YIELD</c> in a <c>§GET</c> is
    /// <c>Calor0209</c>), so a property or indexer whose accessor body yields is
    /// preserved whole as §CSHARP interop. C# then lowers it as before, which keeps
    /// deferred execution, <c>finally</c>-on-Dispose and exception timing exactly.
    /// This happens in the converter, on every surface, independent of rescue.
    /// Yields inside nested local functions belong to those functions, not to the
    /// accessor (lambdas cannot yield in C#). Calor also has no partial property or
    /// indexer, so every <c>partial</c> declaration is preserved too: a native
    /// defining declaration would become a second, auto-implemented member. It is
    /// labelled <c>iterator-accessor</c> when any part in this file yields.
    /// </summary>
    private void RefuseIteratorAccessor(BasePropertyDeclarationSyntax node)
    {
        var feature = GetAccessorInteropFeature(node);
        if (feature != null)
            throw EscalateExpression(node, feature, preserveMember: true);
    }

    private static string? GetAccessorInteropFeature(BasePropertyDeclarationSyntax node)
    {
        if (IsIteratorAccessor(node))
            return "iterator-accessor";
        if (!node.Modifiers.Any(SyntaxKind.PartialKeyword))
            return null;
        var key = PartialMemberKey(node);
        var partners = node.SyntaxTree.GetRoot().DescendantNodes()
            .OfType<BasePropertyDeclarationSyntax>()
            .Where(other => other is PropertyDeclarationSyntax or IndexerDeclarationSyntax)
            .Where(other => other.Modifiers.Any(SyntaxKind.PartialKeyword)
                && PartialMemberKey(other) == key);
        return partners.Any(IsIteratorAccessor) ? "iterator-accessor" : "partial-property";
    }

    private static bool IsIteratorAccessor(BasePropertyDeclarationSyntax node)
        => node.AccessorList?.Accessors
            .Where(accessor => accessor.Body != null)
            .SelectMany(accessor => accessor.Body!.DescendantNodes(
                descendant => descendant is not LocalFunctionStatementSyntax
                    and not AnonymousFunctionExpressionSyntax))
            .OfType<YieldStatementSyntax>()
            .Any() == true;

    // Containing type chain plus member identity. Syntax only, so identifiers use their
    // value text (`@P` is `P`) and indexers match by parameter count (type spellings such
    // as `int`/`System.Int32` differ). A mismatch only changes the label: every partial
    // declaration is preserved either way.
    private static string PartialMemberKey(BasePropertyDeclarationSyntax node)
        => string.Join(".", node.Ancestors().Select(ancestor => ancestor switch
            {
                BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
                TypeDeclarationSyntax type => type.Identifier.ValueText + "`"
                    + (type.TypeParameterList?.Parameters.Count ?? 0),
                _ => null
            }).Where(part => part != null).Reverse())
            + "::" + (node switch
            {
                PropertyDeclarationSyntax property => property.Identifier.ValueText,
                IndexerDeclarationSyntax indexer => "this[" + indexer.ParameterList.Parameters.Count + "]",
                _ => node.Kind().ToString()
            });

    private static string? GetRequiredCapabilityFeature(Exception exception)
        => exception is MemberInteropEscalationException escalation
            && (escalation.FeatureName is "tuple-deconstruction" or "iterator-accessor" or "partial-property"
                or "alias-qualified-value"
                or "explicit-interface" or "null-forgiving-expression"
                or "conditional-expression-hoisting" or "initializer-interop" or "linq-query"
                or "dictionary-initializer" or "default-expression" or "default-lambda-parameter"
                || SyntaxCapabilityClassifier.RequiredUnsupportedFeatures.Contains(
                    escalation.FeatureName))
                ? escalation.FeatureName
                : null;

    /// <summary>
    /// Builds a (potentially nested) MemberPreprocessorBlockNode from an ordered list of branches.
    /// Same right-to-left nesting strategy as BuildPreprocessorNode.
    /// </summary>
    private MemberPreprocessorBlockNode BuildMemberPreprocessorNode(
        TextSpan span,
        List<PreprocessorBranch> branches,
        List<ClassFieldNode> activeFields,
        List<PropertyNode> activeProperties,
        List<ConstructorNode> activeConstructors,
        List<MethodNode> activeMethods,
        List<EventDefinitionNode> activeEvents,
        List<OperatorOverloadNode> activeOperatorOverloads,
        List<CSharpInteropBlockNode>? activeInteropBlocks = null,
        List<AstNode>? activeItems = null,
        List<IndexerNode>? activeIndexers = null)
    {
        activeInteropBlocks ??= new List<CSharpInteropBlockNode>();
        activeIndexers ??= new List<IndexerNode>();
        activeItems ??= activeFields.Cast<AstNode>()
            .Concat(activeProperties)
            .Concat(activeIndexers)
            .Concat(activeConstructors)
            .Concat(activeMethods)
            .Concat(activeEvents)
            .Concat(activeOperatorOverloads)
            .Concat(activeInteropBlocks)
            .ToList();
        if (branches.Count == 0)
        {
            return new MemberPreprocessorBlockNode(span, "UNKNOWN",
                activeFields, activeProperties, activeConstructors,
                activeMethods, activeEvents, activeOperatorOverloads,
                indexers: activeIndexers,
                interopBlocks: activeInteropBlocks,
                items: activeItems);
        }

        // Convert each branch's body
        var convertedBodies = new List<(string? condition, List<ClassFieldNode> fields, List<PropertyNode> properties,
            List<IndexerNode> indexers,
            List<ConstructorNode> constructors, List<MethodNode> methods,
            List<EventDefinitionNode> events, List<OperatorOverloadNode> operatorOverloads,
            List<CSharpInteropBlockNode> interopBlocks, List<AstNode> items)>();

        foreach (var branch in branches)
        {
            if (branch.IsActive)
            {
                convertedBodies.Add((branch.Condition, activeFields, activeProperties, activeIndexers,
                    activeConstructors, activeMethods, activeEvents,
                    activeOperatorOverloads, activeInteropBlocks, activeItems));
            }
            else if (branch.DisabledText != null)
            {
                var (fields, properties, indexers, constructors, methods, events,
                    operatorOverloads, interopBlocks, items) =
                    ConvertDisabledMemberText(branch.DisabledText);
                convertedBodies.Add((branch.Condition, fields, properties, indexers,
                    constructors, methods, events, operatorOverloads,
                    interopBlocks, items));
            }
            else
            {
                convertedBodies.Add((branch.Condition, new List<ClassFieldNode>(), new List<PropertyNode>(),
                    new List<IndexerNode>(),
                    new List<ConstructorNode>(), new List<MethodNode>(),
                    new List<EventDefinitionNode>(), new List<OperatorOverloadNode>(),
                    new List<CSharpInteropBlockNode>(), new List<AstNode>()));
            }
        }

        // Build nested structure from right to left
        MemberPreprocessorBlockNode? currentElse = null;

        for (int idx = convertedBodies.Count - 1; idx >= 1; idx--)
        {
            var (condition, fields, properties, indexers, constructors, methods, events,
                operatorOverloads, interopBlocks, items) = convertedBodies[idx];
            if (condition == null)
            {
                // #else branch — becomes the innermost else (empty condition)
                currentElse = new MemberPreprocessorBlockNode(span, "",
                    fields, properties, constructors, methods, events,
                    operatorOverloads, indexers: indexers,
                    interopBlocks: interopBlocks, items: items);
            }
            else
            {
                // #elif branch — wrap in a new MemberPreprocessorBlockNode
                var elifNode = new MemberPreprocessorBlockNode(span, condition,
                    fields, properties, constructors, methods, events,
                    operatorOverloads, currentElse,
                    indexers: indexers,
                    interopBlocks: interopBlocks, items: items);
                currentElse = elifNode;
            }
        }

        // Build the outermost #if node
        var first = convertedBodies[0];
        return new MemberPreprocessorBlockNode(span, first.condition ?? "IF",
            first.fields, first.properties, first.constructors,
            first.methods, first.events, first.operatorOverloads, currentElse,
            indexers: first.indexers,
            interopBlocks: first.interopBlocks, items: first.items);
    }

    /// <summary>
    /// Scans the compilation unit for top-level #if directives that wrap entire type declarations.
    /// When Roslyn encounters #if with a false condition, it excludes the type from the syntax tree
    /// and stores the disabled text as trivia. This method finds those blocks and converts them.
    /// </summary>
    private void ScanModuleLevelPreprocessorBlocks(CompilationUnitSyntax root)
    {
        // Collect all trivia from the compilation unit
        var allTrivia = root.DescendantTrivia(descendIntoTrivia: true).ToList();

        string? currentCondition = null;
        var branches = new List<(string? condition, string? disabledText)>();
        int depth = 0;
        bool inTopLevelIf = false;

        for (int i = 0; i < allTrivia.Count; i++)
        {
            var trivia = allTrivia[i];

            if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
            {
                if (!inTopLevelIf && depth == 0)
                {
                    // Check if this is a module-level #if (not inside a type/method)
                    var parentToken = trivia.Token;
                    var parentNode = parentToken.Parent;
                    bool isModuleLevel = parentNode is CompilationUnitSyntax
                        || parentNode is BaseNamespaceDeclarationSyntax
                        || (parentNode?.Parent is CompilationUnitSyntax)
                        || (parentNode?.Parent is BaseNamespaceDeclarationSyntax);

                    if (isModuleLevel && trivia.GetStructure() is IfDirectiveTriviaSyntax ifDir)
                    {
                        currentCondition = ifDir.Condition.ToString();
                        inTopLevelIf = true;
                        continue;
                    }
                }
                if (inTopLevelIf) depth++;
            }
            else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
            {
                if (inTopLevelIf && depth > 0) { depth--; continue; }
                if (inTopLevelIf && depth == 0)
                {
                    // End of our top-level #if — build the block if we have disabled text
                    if (branches.Count > 0 || currentCondition != null)
                    {
                        BuildModuleLevelPreprocessorBlock(currentCondition, branches);
                    }
                    inTopLevelIf = false;
                    currentCondition = null;
                    branches.Clear();
                }
            }
            else if (inTopLevelIf && depth == 0)
            {
                if (trivia.IsKind(SyntaxKind.ElifDirectiveTrivia))
                {
                    var elifCond = (trivia.GetStructure() as ElifDirectiveTriviaSyntax)?.Condition.ToString();
                    branches.Add((currentCondition, null));
                    currentCondition = elifCond;
                }
                else if (trivia.IsKind(SyntaxKind.ElseDirectiveTrivia))
                {
                    branches.Add((currentCondition, null));
                    currentCondition = null; // #else has no condition
                }
                else if (trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                {
                    // Accumulate disabled text for the current branch
                    var text = trivia.ToString();
                    if (branches.Count > 0)
                    {
                        var last = branches[^1];
                        branches[^1] = (last.condition, (last.disabledText ?? "") + text);
                    }
                    else
                    {
                        // First branch (the #if condition itself) — store as first branch
                        branches.Add((currentCondition, text));
                        currentCondition = "__active__"; // marker — this branch has been stored
                    }
                }
            }
        }
    }

    /// <summary>
    /// Builds a TypePreprocessorBlockNode from module-level preprocessor branches
    /// where the code was disabled by Roslyn.
    /// </summary>
    private void BuildModuleLevelPreprocessorBlock(
        string? condition,
        List<(string? condition, string? disabledText)> branches)
    {
        if (branches.Count == 0) return;

        var convertedBranches = new List<(string condition, List<ClassDefinitionNode> classes,
            List<InterfaceDefinitionNode> interfaces, List<EnumDefinitionNode> enums,
            List<DelegateDefinitionNode> delegates, List<UsingDirectiveNode> usings)>();

        foreach (var (branchCondition, disabledText) in branches)
        {
            var cond = branchCondition ?? "";
            if (cond == "__active__") cond = condition ?? "IF";

            if (!string.IsNullOrEmpty(disabledText))
            {
                var (classes, interfaces, enums, delegates, usings) = ConvertDisabledTypeText(disabledText);
                if (classes.Count > 0 || interfaces.Count > 0 || enums.Count > 0 || delegates.Count > 0 || usings.Count > 0)
                {
                    convertedBranches.Add((cond, classes, interfaces, enums, delegates, usings));
                }
            }
        }

        if (convertedBranches.Count == 0) return;

        // Build nested structure right-to-left
        TypePreprocessorBlockNode? currentElse = null;
        for (int idx = convertedBranches.Count - 1; idx >= 1; idx--)
        {
            var (cond, classes, interfaces, enums, delegates, usings) = convertedBranches[idx];
            currentElse = new TypePreprocessorBlockNode(TextSpan.Empty, cond,
                classes, interfaces, enums, delegates, currentElse, usings);
        }

        var first = convertedBranches[0];
        var ppNode = new TypePreprocessorBlockNode(TextSpan.Empty, first.condition,
            first.classes, first.interfaces, first.enums, first.delegates, currentElse, first.usings);

        _typePreprocessorBlocks.Add(ppNode);
        _context.RecordFeatureUsage("preprocessor-directive");
    }

    /// <summary>
    /// Wraps a type declaration that has #if trivia into a TypePreprocessorBlockNode.
    /// Saves/restores the type collection lists and captures the active branch.
    /// </summary>
    private void WrapTypeInPreprocessorBlock(MemberDeclarationSyntax typeDecl, string condition)
    {
        var span = GetTextSpan(typeDecl);

        // Save current type lists
        var savedClasses = _classes.ToList();
        var savedInterfaces = _interfaces.ToList();
        var savedEnums = _enums.ToList();
        var savedDelegates = _delegates.ToList();

        _classes.Clear();
        _interfaces.Clear();
        _enums.Clear();
        _delegates.Clear();

        // Convert the active type (it's inside the #if's active branch)
        _insideTypePreprocessorConversion = true;
        try
        {
            switch (typeDecl)
            {
                case ClassDeclarationSyntax cls:
                    VisitClassDeclaration(cls);
                    break;
                case RecordDeclarationSyntax rec:
                    VisitRecordDeclaration(rec);
                    break;
                case StructDeclarationSyntax str:
                    VisitStructDeclaration(str);
                    break;
                case InterfaceDeclarationSyntax iface:
                    VisitInterfaceDeclaration(iface);
                    break;
                case EnumDeclarationSyntax en:
                    VisitEnumDeclaration(en);
                    break;
                case DelegateDeclarationSyntax del:
                    VisitDelegateDeclaration(del);
                    break;
            }
        }
        finally
        {
            _insideTypePreprocessorConversion = false;
        }

        // Capture what was added
        var activeClasses = _classes.ToList();
        var activeInterfaces = _interfaces.ToList();
        var activeEnums = _enums.ToList();
        var activeDelegates = _delegates.ToList();

        // Restore saved lists
        _classes.Clear();
        _classes.AddRange(savedClasses);
        _interfaces.Clear();
        _interfaces.AddRange(savedInterfaces);
        _enums.Clear();
        _enums.AddRange(savedEnums);
        _delegates.Clear();
        _delegates.AddRange(savedDelegates);

        // Extract disabled branches from trivia
        var branches = ExtractTypePreprocessorBranches(typeDecl);

        var ppNode = BuildTypePreprocessorNode(span, condition,
            activeClasses, activeInterfaces, activeEnums, activeDelegates, branches);

        AssociatePreprocessorNamespace(
            ppNode,
            GetCurrentNamespaceIdentity(),
            GetCurrentNamespaceScopeId());
        _typePreprocessorBlocks.Add(ppNode);
    }

    /// <summary>
    /// Checks if a type declaration is wrapped in a top-level #if directive.
    /// Returns the condition string if found, null otherwise.
    /// </summary>
    private static string? GetTypePreprocessorCondition(MemberDeclarationSyntax typeDecl)
    {
        var leadingTrivia = typeDecl.GetLeadingTrivia();
        string? condition = null;
        foreach (var trivia in leadingTrivia)
        {
            if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia) &&
                trivia.GetStructure() is IfDirectiveTriviaSyntax ifDir)
            {
                condition = ifDir.Condition.ToString();
            }
        }

        // Verify there's a matching #endif in the trailing trivia
        if (condition != null)
        {
            var trailingTrivia = typeDecl.GetTrailingTrivia();
            bool hasEndif = trailingTrivia.Any(t => t.IsKind(SyntaxKind.EndIfDirectiveTrivia));
            if (!hasEndif)
            {
                // Check if #endif is attached to the next token or the closing brace
                var lastToken = typeDecl.GetLastToken();
                var trailingOfLast = lastToken.TrailingTrivia;
                hasEndif = trailingOfLast.Any(t => t.IsKind(SyntaxKind.EndIfDirectiveTrivia));
            }
            if (!hasEndif)
                return null; // Not a complete wrapping #if
        }

        return condition;
    }

    /// <summary>
    /// Extracts disabled branch text and conditions from the trivia of a #if-wrapped type declaration.
    /// Returns a list of (condition, disabledText) pairs for #elif/#else branches.
    /// </summary>
    private static List<PreprocessorBranch> ExtractTypePreprocessorBranches(MemberDeclarationSyntax typeDecl)
    {
        var branches = new List<PreprocessorBranch>();
        var allTrivia = typeDecl.DescendantTrivia(descendIntoTrivia: true).ToList();

        string? currentCondition = null;
        string? currentDisabled = null;
        bool foundIf = false;
        int depth = 0;

        foreach (var trivia in allTrivia)
        {
            if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
            {
                if (!foundIf)
                {
                    foundIf = true;
                    if (trivia.GetStructure() is IfDirectiveTriviaSyntax ifDir)
                        currentCondition = ifDir.Condition.ToString();
                }
                else
                {
                    depth++;
                }
            }
            else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
            {
                if (depth > 0) { depth--; continue; }
                // End of our top-level #if — record any remaining branch
                if (currentDisabled != null || currentCondition == null)
                {
                    branches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = currentDisabled,
                        IsActive = false
                    });
                }
                break;
            }
            else if (depth > 0)
            {
                continue;
            }
            else if (trivia.IsKind(SyntaxKind.ElifDirectiveTrivia))
            {
                // Save current disabled text for the previous branch
                if (currentDisabled != null)
                {
                    branches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = currentDisabled,
                        IsActive = false
                    });
                }
                if (trivia.GetStructure() is ElifDirectiveTriviaSyntax elifDir)
                    currentCondition = elifDir.Condition.ToString();
                else
                    currentCondition = "ELIF";
                currentDisabled = null;
            }
            else if (trivia.IsKind(SyntaxKind.ElseDirectiveTrivia))
            {
                if (currentDisabled != null)
                {
                    branches.Add(new PreprocessorBranch
                    {
                        Condition = currentCondition,
                        DisabledText = currentDisabled,
                        IsActive = false
                    });
                }
                currentCondition = null; // #else has no condition
                currentDisabled = null;
            }
            else if (trivia.IsKind(SyntaxKind.DisabledTextTrivia) && foundIf && depth == 0)
            {
                currentDisabled = (currentDisabled ?? "") + trivia.ToString();
            }
        }

        return branches;
    }

    /// <summary>
    /// Converts disabled type text (from preprocessor branches) into type definition nodes.
    /// Parses the text as a C# compilation unit and converts any type declarations found.
    /// </summary>
    private (List<ClassDefinitionNode> classes, List<InterfaceDefinitionNode> interfaces,
             List<EnumDefinitionNode> enums, List<DelegateDefinitionNode> delegates,
             List<UsingDirectiveNode> usings)
        ConvertDisabledTypeText(string disabledText)
    {
        var classes = new List<ClassDefinitionNode>();
        var interfaces = new List<InterfaceDefinitionNode>();
        var enums = new List<EnumDefinitionNode>();
        var delegates = new List<DelegateDefinitionNode>();
        var usings = new List<UsingDirectiveNode>();

        try
        {
            var tree = CSharpSyntaxTree.ParseText(
                disabledText,
                _parseOptions);
            var root = tree.GetCompilationUnitRoot();

            // Extract using directives
            foreach (var usingDir in root.Usings)
            {
                if (usingDir.NamespaceOrType != null)
                {
                    var namespaceName = usingDir.NamespaceOrType.ToString();
                    var isStatic = usingDir.StaticKeyword.IsKind(SyntaxKind.StaticKeyword);
                    var isGlobal = usingDir.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword);
                    var alias = usingDir.Alias?.Name.ToString();
                    usings.Add(new UsingDirectiveNode(
                        TextSpan.Empty,
                        namespaceName,
                        alias,
                        isStatic,
                        isGlobal,
                        isGlobal ? null : _context.CurrentNamespace,
                        isGlobal ? null : _context.CurrentNamespaceScopeId));
                }
            }

            foreach (var member in root.Members)
            {
                try
                {
                    switch (member)
                    {
                        case UnionDeclarationSyntax union:
                            VisitUnionDeclaration(union);
                            break;
                        case ClassDeclarationSyntax or RecordDeclarationSyntax or StructDeclarationSyntax:
                            // Save and restore state
                            var savedClasses = _classes.ToList();
                            _classes.Clear();
                            if (member is ClassDeclarationSyntax topClass) VisitClassDeclaration(topClass);
                            else if (member is RecordDeclarationSyntax topRecord) VisitRecordDeclaration(topRecord);
                            else if (member is StructDeclarationSyntax topStruct) VisitStructDeclaration(topStruct);
                            classes.AddRange(_classes);
                            _classes.Clear();
                            _classes.AddRange(savedClasses);
                            break;
                        case InterfaceDeclarationSyntax ifaceDecl:
                            var savedInterfaces = _interfaces.ToList();
                            _interfaces.Clear();
                            VisitInterfaceDeclaration(ifaceDecl);
                            interfaces.AddRange(_interfaces);
                            _interfaces.Clear();
                            _interfaces.AddRange(savedInterfaces);
                            break;
                        case EnumDeclarationSyntax enumDecl:
                            var savedEnums = _enums.ToList();
                            _enums.Clear();
                            VisitEnumDeclaration(enumDecl);
                            enums.AddRange(_enums);
                            _enums.Clear();
                            _enums.AddRange(savedEnums);
                            break;
                        case DelegateDeclarationSyntax delDecl:
                            var savedDelegates = _delegates.ToList();
                            _delegates.Clear();
                            VisitDelegateDeclaration(delDecl);
                            delegates.AddRange(_delegates);
                            _delegates.Clear();
                            _delegates.AddRange(savedDelegates);
                            break;
                    }
                }
                catch
                {
                    // Skip unconvertible types in disabled branches
                }
            }

            // Also check inside namespace declarations
            foreach (var ns in root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>())
            {
                foreach (var member in ns.Members)
                {
                    try
                    {
                        switch (member)
                        {
                            case UnionDeclarationSyntax union:
                                VisitUnionDeclaration(union);
                                break;
                            case ClassDeclarationSyntax or RecordDeclarationSyntax or StructDeclarationSyntax:
                                var savedClasses2 = _classes.ToList();
                                _classes.Clear();
                                if (member is ClassDeclarationSyntax nsClass) VisitClassDeclaration(nsClass);
                                else if (member is RecordDeclarationSyntax nsRecord) VisitRecordDeclaration(nsRecord);
                                else if (member is StructDeclarationSyntax nsStruct) VisitStructDeclaration(nsStruct);
                                classes.AddRange(_classes);
                                _classes.Clear();
                                _classes.AddRange(savedClasses2);
                                break;
                            case InterfaceDeclarationSyntax ifaceDecl2:
                                var savedInterfaces2 = _interfaces.ToList();
                                _interfaces.Clear();
                                VisitInterfaceDeclaration(ifaceDecl2);
                                interfaces.AddRange(_interfaces);
                                _interfaces.Clear();
                                _interfaces.AddRange(savedInterfaces2);
                                break;
                            case EnumDeclarationSyntax enumDecl2:
                                var savedEnums2 = _enums.ToList();
                                _enums.Clear();
                                VisitEnumDeclaration(enumDecl2);
                                enums.AddRange(_enums);
                                _enums.Clear();
                                _enums.AddRange(savedEnums2);
                                break;
                            case DelegateDeclarationSyntax delDecl2:
                                var savedDelegates2 = _delegates.ToList();
                                _delegates.Clear();
                                VisitDelegateDeclaration(delDecl2);
                                delegates.AddRange(_delegates);
                                _delegates.Clear();
                                _delegates.AddRange(savedDelegates2);
                                break;
                        }
                    }
                    catch
                    {
                        // Skip unconvertible types
                    }
                }
            }
        }
        catch
        {
            // If text can't be parsed, return empty lists
        }

        return (classes, interfaces, enums, delegates, usings);
    }

    /// <summary>
    /// Builds a TypePreprocessorBlockNode with active types and disabled branches.
    /// </summary>
    private TypePreprocessorBlockNode BuildTypePreprocessorNode(
        TextSpan span,
        string condition,
        List<ClassDefinitionNode> activeClasses,
        List<InterfaceDefinitionNode> activeInterfaces,
        List<EnumDefinitionNode> activeEnums,
        List<DelegateDefinitionNode> activeDelegates,
        List<PreprocessorBranch> disabledBranches)
    {
        if (disabledBranches.Count == 0)
        {
            return new TypePreprocessorBlockNode(span, condition,
                activeClasses, activeInterfaces, activeEnums, activeDelegates);
        }

        // Convert disabled branches and build right-to-left nested structure
        var convertedBodies = new List<(string? condition, List<ClassDefinitionNode> classes,
            List<InterfaceDefinitionNode> interfaces, List<EnumDefinitionNode> enums,
            List<DelegateDefinitionNode> delegates, List<UsingDirectiveNode> usings)>();

        // First entry is the active branch (no conditional usings)
        convertedBodies.Add((condition, activeClasses, activeInterfaces, activeEnums, activeDelegates, new List<UsingDirectiveNode>()));

        foreach (var branch in disabledBranches)
        {
            if (branch.DisabledText != null)
            {
                var (classes, interfaces, enums, delegates, usings) = ConvertDisabledTypeText(branch.DisabledText);
                convertedBodies.Add((branch.Condition, classes, interfaces, enums, delegates, usings));
            }
            else
            {
                convertedBodies.Add((branch.Condition, new List<ClassDefinitionNode>(),
                    new List<InterfaceDefinitionNode>(), new List<EnumDefinitionNode>(),
                    new List<DelegateDefinitionNode>(), new List<UsingDirectiveNode>()));
            }
        }

        TypePreprocessorBlockNode? currentElse = null;
        for (int idx = convertedBodies.Count - 1; idx >= 1; idx--)
        {
            var (cond, classes, interfaces, enums, delegates, usings) = convertedBodies[idx];
            if (cond == null)
            {
                currentElse = new TypePreprocessorBlockNode(span, "",
                    classes, interfaces, enums, delegates, usings: usings);
            }
            else
            {
                currentElse = new TypePreprocessorBlockNode(span, cond,
                    classes, interfaces, enums, delegates, currentElse, usings);
            }
        }

        var first = convertedBodies[0];
        return new TypePreprocessorBlockNode(span, first.condition ?? "IF",
            first.classes, first.interfaces, first.enums, first.delegates, currentElse, first.usings);
    }

    private IReadOnlyList<StatementNode> ConvertBlock(BlockSyntax block)
    {
        var statements = new List<StatementNode>();

        // #777 (WS-W4 D4): local functions are never hoisted (orphaned call or
        // silent rebind). 0.25 F3 (#847): if ALL are in the native slice they
        // convert in place; otherwise the whole member escalates to §CSHARP.
        if (block.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax)
        {
            var localFn = block.DescendantNodes()
                .OfType<LocalFunctionStatementSyntax>()
                .FirstOrDefault(local => !IsNativeLocalFunction(local));
            if (localFn != null)
                throw EscalateExpression(localFn, "local-function");
            // #943 (D1 RO-UNS-1): ref locals/returns, conditional refs, by-reference lambdas and
            // by-reference arguments to constructors or indexers have no native form.
            var byReference = FeatureSupport.FindBlockByReferencePreservation(block);
            if (byReference != null)
                throw EscalateExpression(byReference, "ref-parameter");
        }

        // Extract preprocessor regions from trivia
        var ppRegions = ExtractPreprocessorRegions(block);
        var directCompilerDirectives = GetCompilerDirectivesForScopeAndRegions(
            block,
            ppRegions);
        EnsureInactiveCompilerDirectives(
            block.SyntaxTree,
            ppRegions,
            directCompilerDirectives);
        var ppRegionsByStart = new Dictionary<int, PreprocessorRegion>();
        var ppCoveredIndices = new HashSet<int>();
        foreach (var region in ppRegions)
        {
            ppRegionsByStart.TryAdd(region.ActiveStart, region);
            for (int idx = region.ActiveStart; idx < region.ActiveEnd; idx++)
                ppCoveredIndices.Add(idx);
        }

        for (int stmtIndex = 0; stmtIndex < block.Statements.Count; stmtIndex++)
        {
            // Handle preprocessor regions
            if (ppRegionsByStart.TryGetValue(stmtIndex, out var ppRegion))
            {
                _context.RecordFeatureUsage("preprocessor-directive");
                var span = GetTextSpanAt(
                    block.SyntaxTree,
                    ppRegion.SourceStart);

                // Convert active (parsed) body statements. #1574: statements hoisted while
                // converting a statement (`_pendingStatements`) run before it, so they are
                // flushed and ordered under that statement's start, never dropped.
                var keyedStatements = new List<(int Start, StatementNode Node)>();
                for (int bi = ppRegion.ActiveStart; bi < ppRegion.ActiveEnd; bi++)
                {
                    _pendingStatements.Clear();
                    var ppConverted = ConvertStatement(block.Statements[bi]);
                    if (ppConverted == null)
                        continue;
                    var flushed = new List<StatementNode>();
                    FlushPendingStatements(flushed);
                    flushed.Add(ppConverted);
                    keyedStatements.AddRange(flushed.Select(node => (ppConverted.Span.Start, node)));
                }
                keyedStatements.AddRange(directCompilerDirectives
                    .Where(directive => directive.IsActive
                        && IsDirectiveInRegion(directive, ppRegion)
                        && ReferenceEquals(GetDirectiveScope(directive), block))
                    .Select(directive => (StatementNode)CreateCompilerDirectiveInterop(directive))
                    .Select(node => (node.Span.Start, node)));
                var activeStatements = keyedStatements
                    .OrderBy(entry => entry.Start)
                    .Select(entry => entry.Node)
                    .ToList();

                statements.Add(BuildPreprocessorNode(span, ppRegion.Branches, activeStatements));

                // Skip past the region
                stmtIndex = ppRegion.ActiveEnd - 1; // loop will increment
                continue;
            }

            // Skip indices covered by a preprocessor region (shouldn't happen due to skip above, but safety)
            if (ppCoveredIndices.Contains(stmtIndex))
                continue;

            ConvertStatementInto(statements, block.Statements[stmtIndex]);
        }


        // Handle preprocessor regions with no parsed statements (entirely disabled text on close brace)
        if (ppRegionsByStart.TryGetValue(block.Statements.Count, out var trailingPP))
        {
            _context.RecordFeatureUsage("preprocessor-directive");
            var activeDirectives = directCompilerDirectives
                .Where(directive => directive.IsActive
                    && IsDirectiveInRegion(directive, trailingPP)
                    && ReferenceEquals(GetDirectiveScope(directive), block))
                .Select(directive =>
                    (StatementNode)CreateCompilerDirectiveInterop(directive))
                .ToList();
            statements.Add(BuildPreprocessorNode(
                GetTextSpanAt(block.SyntaxTree, trailingPP.SourceStart),
                trailingPP.Branches,
                activeDirectives));
        }

        var compilerDirectives = directCompilerDirectives
            .Where(directive => !ppRegions.Any(region =>
                IsDirectiveInRegion(directive, region)))
            .Select(CreateCompilerDirectiveInterop)
            .ToList();
        if (compilerDirectives.Count == 0)
            return statements;
        var ordered = new List<StatementNode>();
        var directiveIndex = 0;
        foreach (var statement in statements)
        {
            while (directiveIndex < compilerDirectives.Count
                && compilerDirectives[directiveIndex].Span.Start <= statement.Span.Start)
            {
                ordered.Add(compilerDirectives[directiveIndex++]);
            }
            ordered.Add(statement);
        }
        ordered.AddRange(compilerDirectives.Skip(directiveIndex));
        return ordered;
    }

    /// <summary>
    /// Converts one statement into <paramref name="statements"/>: the statements it hoists come
    /// first, then the statement itself. ConvertBlock uses it for each statement, and
    /// ConvertEmbeddedStatement for an unbraced body or a switch section (#1632), so a hoisted
    /// statement always lands right before the statement that produced it.
    /// </summary>
    private void ConvertStatementInto(List<StatementNode> statements, StatementSyntax statement)
    {
        // #943 (D1 RO-DECL-1): a statement with lowered out declarations that any part of was
        // kept as C# would declare the names twice; checked once the statement is converted.
        if (ConvertStatementIntoCore(statements, statement) is { } lossMark
            && _context.Losses.Count > lossMark)
            throw EscalateExpression(statement, "out-var");
    }

    // Returns the loss count after lowering out declarations, or null when none were lowered.
    private int? ConvertStatementIntoCore(List<StatementNode> statements, StatementSyntax statement)
    {
        int? lowered = null;
        if (_conditionalInteropStatementStarts.Contains(statement.SpanStart)
            || _compilerDirectiveInteropStatementStarts.Contains(
                statement.SpanStart))
        {
            statements.Add(ConvertStatement(statement)!);
            return lowered;
        }

        // Clear pending statements before each statement conversion.
        // Expression-level chain hoisting in ConvertInvocationExpression may add
        // temp bind statements here; they must be flushed before the containing statement.
        _pendingStatements.Clear();

        // #1632 audit: `L: statement` is the label, then the statement with whatever it hoists
        // (a jump to L runs those too). The statement used to be dropped.
        if (statement is LabeledStatementSyntax labeled)
        {
            statements.Add(ConvertLabel(labeled));
            ConvertStatementInto(statements, labeled.Statement);
            return lowered;
        }

        // #943 (D1 RO-DECL-1): pre-declare lowerable out variables in this block.
        var outDeclarations = LowerOutDeclarations(statement);
        statements.AddRange(outDeclarations);
        if (outDeclarations.Count > 0)
            lowered = _context.Losses.Count;

        // Handle local declarations with multiple variables specially
        if (statement is LocalDeclarationStatementSyntax localDecl && localDecl.Declaration.Variables.Count > 1)
        {
            statements.AddRange(ConvertLocalDeclarationMultiple(localDecl));
            FlushPendingStatements(statements);
            return lowered;
        }

        // Handle chained method calls in local declarations (e.g., var x = a.Where(...).First())
        // Skip chains handled by native operations (string, StringBuilder, regex, char)
        if (statement is LocalDeclarationStatementSyntax chainDecl
            && chainDecl.Declaration.Variables.Count == 1
            && chainDecl.Declaration.Variables[0].Initializer?.Value is InvocationExpressionSyntax chainInit
            && IsChainedInvocation(chainInit)
            && !WouldChainUseNativeOps(chainInit))
        {
            // CollectChainSteps may hoist lambdas to _pendingStatements;
            // flush them before the chain binds so they are defined in order.
            var localChainResults = DecomposeChainedLocalDeclaration(chainDecl);
            FlushPendingStatements(statements);
            statements.AddRange(localChainResults);
            return lowered;
        }

        // Handle chained method calls in expression statements (e.g., a.Where(...).ToList())
        // Skip chains handled by native operations (string, StringBuilder, regex, char)
        if (statement is ExpressionStatementSyntax exprStmt
            && exprStmt.Expression is InvocationExpressionSyntax chainExpr
            && IsChainedInvocation(chainExpr)
            && !WouldChainUseNativeOps(chainExpr))
        {
            // CollectChainSteps may hoist lambdas to _pendingStatements;
            // flush them before the chain binds so they are defined in order.
            var exprChainResults = DecomposeChainedExpressionStatement(exprStmt);
            FlushPendingStatements(statements);
            statements.AddRange(exprChainResults);
            return lowered;
        }

        // Handle chained method calls in return statements (e.g., return items.Where(...).First())
        // Skip chains handled by native operations (string, StringBuilder, regex, char)
        if (statement is ReturnStatementSyntax returnStmt
            && returnStmt.Expression is InvocationExpressionSyntax returnChain
            && IsChainedInvocation(returnChain)
            && !WouldChainUseNativeOps(returnChain))
        {
            // CollectChainSteps may hoist lambdas to _pendingStatements;
            // flush them before the chain binds so they are defined in order.
            var chainResults = DecomposeChainedReturnStatement(returnStmt);
            FlushPendingStatements(statements);
            statements.AddRange(chainResults);
            return lowered;
        }

        // #777 (WS-W4 D4): local functions are never hoisted — the lowering is
        // unsound (orphaned call site build-breaks or silently rebinds to a
        // same-named member). Escalate to §CSHARP interop. The member-body scan
        // at the top of ConvertBlock normally throws first; this backstops any
        // other path (e.g. a top-level-statement local function, caught by
        // VisitGlobalStatement).
        if (statement is LocalFunctionStatementSyntax localFunc)
        {
            if (!IsNativeLocalFunction(localFunc))
                throw EscalateExpression(localFunc, "local-function");
            statements.AddRange(ConvertLocalFunction(localFunc));
            return lowered;
        }

        // Handle lock statements: comment before body (correct semantic order)
        if (statement is LockStatementSyntax lockStmt)
        {
            // #1632: anything the header hoisted runs before the statement.
            var produced = ConvertLockStatements(lockStmt);
            FlushPendingStatements(statements);
            statements.AddRange(produced);
            return lowered;
        }

        // Handle checked/unchecked statements: comment before body
        if (statement is CheckedStatementSyntax checkedStmt)
        {
            // #1632: anything the header hoisted runs before the statement.
            var produced = ConvertCheckedStatements(checkedStmt);
            FlushPendingStatements(statements);
            statements.AddRange(produced);
            return lowered;
        }

        // Handle for statements: initializers before while (for non-standard patterns)
        if (statement is ForStatementSyntax forStmt)
        {
            // #1632: anything the header hoisted runs before the statement.
            var produced = ConvertForStatements(forStmt);
            FlushPendingStatements(statements);
            statements.AddRange(produced);
            return lowered;
        }

        if (statement is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax tupleDeclaration }
            && TryConvertTupleDeclaration(tupleDeclaration, GetTextSpan(statement)) is { } declarationStatements)
        {
            statements.AddRange(declarationStatements);
            return lowered;
        }

        var converted = ConvertStatement(statement);
        if (converted != null)
        {
            // Flush any hoisted temp binds from expression-level chains BEFORE the statement
            FlushPendingStatements(statements);
            statements.Add(converted);
        }
        return lowered;
    }

    /// <summary>
    /// #1632: converts the body of an if/else, loop, using, lock or fixed statement. An unbraced
    /// body becomes a block of its own, so statements hoisted while converting it run inside
    /// the body, right before it, never before the enclosing statement.
    /// </summary>
    private List<StatementNode> ConvertEmbeddedStatement(StatementSyntax statement)
    {
        if (statement is BlockSyntax block)
            return ConvertBlock(block).ToList();
        return ConvertStatementList([statement]);
    }

    /// <summary>
    /// #1632: converts statements that form one scope without braces (an unbraced body, a switch
    /// section), each preceded by the statements it hoists. Pending statements of the enclosing
    /// statement are kept aside and restored.
    /// </summary>
    private List<StatementNode> ConvertStatementList(IEnumerable<StatementSyntax> statements)
    {
        var enclosing = _pendingStatements.ToList();
        _pendingStatements.Clear();
        try
        {
            var result = new List<StatementNode>();
            foreach (var statement in statements)
                ConvertStatementInto(result, statement);
            return result;
        }
        finally
        {
            _pendingStatements.Clear();
            _pendingStatements.AddRange(enclosing);
        }
    }

    /// <summary>
    /// Flushes any pending hoisted statements (from expression-level chain decomposition)
    /// into the target list, then clears the pending list.
    /// </summary>
    private void FlushPendingStatements(List<StatementNode> target)
    {
        if (_pendingStatements.Count > 0)
        {
            target.AddRange(_pendingStatements);
            _pendingStatements.Clear();
        }
    }

    private StatementNode? ConvertStatement(StatementSyntax statement)
    {
        var conditionalFragment =
            _conditionalInteropStatementStarts.Contains(statement.SpanStart);
        var compilerDirectivePlacement =
            _compilerDirectiveInteropStatementStarts.Contains(
                statement.SpanStart);
        if (conditionalFragment || compilerDirectivePlacement)
        {
            return PreserveRawStatement(
                GetTextSpan(statement), statement.ToFullString(),
                conditionalFragment
                    ? "conditional-expression-fragment"
                    : "compiler-directive-placement",
                conditionalFragment
                    ? $"Statement preserved verbatim because conditional directives occur inside its expression: {TruncateForMessage(statement.ToFullString().Trim())}"
                    : $"Statement preserved verbatim because a compiler directive occurs in an unmodeled nested statement scope: {TruncateForMessage(statement.ToFullString().Trim())}",
                statement.GetLocation().GetLineSpan().StartLinePosition.Line + 1, statement);
        }
        _context.Stats.StatementsConverted++;

        try
        {
            return statement switch
            {
                ReturnStatementSyntax returnStmt => ConvertReturnStatement(returnStmt),
                ExpressionStatementSyntax exprStmt => ConvertExpressionStatement(exprStmt),
                LocalDeclarationStatementSyntax localDecl => ConvertLocalDeclaration(localDecl),
                IfStatementSyntax ifStmt => ConvertIfStatement(ifStmt),
                ForStatementSyntax forStmt => ConvertForStatement(forStmt),
                ForEachStatementSyntax forEachStmt => ConvertForEachStatement(forEachStmt),
                ForEachVariableStatementSyntax forEachVariable => ConvertForEachDeconstruction(forEachVariable),
                WhileStatementSyntax whileStmt => ConvertWhileStatement(whileStmt),
                DoStatementSyntax doStmt => ConvertDoWhileStatement(doStmt),
                TryStatementSyntax tryStmt => ConvertTryStatement(tryStmt),
                ThrowStatementSyntax throwStmt => ConvertThrowStatement(throwStmt),
                BlockSyntax blockStmt => ConvertBlockAsStatement(blockStmt),
                SwitchStatementSyntax switchStmt => ConvertSwitchStatement(switchStmt),
                BreakStatementSyntax breakStmt => ConvertBreakStatement(breakStmt),
                ContinueStatementSyntax continueStmt => ConvertContinueStatement(continueStmt),
                GotoStatementSyntax gotoStmt => ConvertGotoStatement(gotoStmt),
                LabeledStatementSyntax labeledStmt => ConvertLabeledStatement(labeledStmt),
                UsingStatementSyntax usingStmt => ConvertUsingStatement(usingStmt),
                YieldStatementSyntax yieldStmt => ConvertYieldStatement(yieldStmt),
                LockStatementSyntax lockStmt => ConvertLockStatement(lockStmt),
                CheckedStatementSyntax checkedStmt => ConvertCheckedStatement(checkedStmt),
                UnsafeStatementSyntax unsafeStmt => ConvertUnsafeStatement(unsafeStmt),
                FixedStatementSyntax fixedStmt => ConvertFixedStatement(fixedStmt),
                EmptyStatementSyntax => null, // C# empty statement (;) — skip
                _ => HandleUnsupportedStatement(statement)
            };
        }
        // #1144: an escalation is preserved in every C#-preserving mode (at the member
        // boundary if not here), so it does not attribute passthrough; a gate-caused
        // escalation (ConvertExpression's crash containment) already did.
        catch (Exception ex) when (ex is MemberInteropEscalationException escalation
            ? !escalation.PreserveMember && _context.PreservesCSharp
            : _context.ShouldPreserveCSharp)
        {
            // In C#-preserving modes an escalated (or crashed) expression is
            // contained at the nearest statement boundary: the statement is
            // preserved verbatim and counted as a loss (#770). In Standard mode
            // escalation propagates to the containing member boundary instead.
            // Discard partial conversions hoisted while converting the failed
            // statement — flushing them would duplicate its side effects next
            // to the verbatim preservation (#836 C1).
            _pendingStatements.Clear();
            _context.IncrementSkipped();
            return PreserveRawStatement(
                GetTextSpan(statement), statement.ToFullString(),
                ex is MemberInteropEscalationException esc ? esc.FeatureName : "conversion-error",
                $"Statement preserved as raw C#: {TruncateForMessage(statement.ToString())}",
                statement.GetLocation().GetLineSpan().StartLinePosition.Line + 1, statement);
        }
    }

    private StatementNode? HandleUnsupportedStatement(StatementSyntax statement)
    {
        var featureName = FeatureSupport.GetStatementFallbackFeature(statement.Kind());
        return HandleUnsupportedStatement(statement, featureName);
    }

    private StatementNode? HandleUnsupportedStatement(StatementSyntax statement, string featureName)
    {
        var lineSpan = statement.GetLocation().GetLineSpan();
        _context.AddWarning(
            $"Unsupported statement: {featureName}",
            feature: featureName,
            line: lineSpan.StartLinePosition.Line + 1,
            column: lineSpan.StartLinePosition.Character + 1);
        _context.IncrementSkipped();

        // In Interop mode, preserve unsupported statements as raw C# passthrough
        if (_context.ShouldPreserveCSharp)
        {
            return PreserveRawStatement(
                GetTextSpan(statement), statement.ToFullString(), featureName,
                $"Statement preserved as raw C#: {TruncateForMessage(statement.ToString())}",
                lineSpan.StartLinePosition.Line + 1, statement);
        }

        // Return a fallback comment node instead of null
        return CreateFallbackStatement(statement, featureName);
    }

    private ReturnStatementNode ConvertReturnStatement(ReturnStatementSyntax node)
    {
        var expr = node.Expression != null ? ConvertExpression(node.Expression) : null;
        _context.IncrementConverted();
        return new ReturnStatementNode(GetTextSpan(node), expr);
    }

    private ContinueStatementNode ConvertContinueStatement(ContinueStatementSyntax node)
    {
        if (node.Name != null)
            throw EscalateExpression(node, "labeled-loop-jump", preserveMember: true);
        _context.RecordFeatureUsage("continue");
        _context.IncrementConverted();
        return new ContinueStatementNode(GetTextSpan(node));
    }

    private BreakStatementNode ConvertBreakStatement(BreakStatementSyntax node)
    {
        if (node.Name != null)
            throw EscalateExpression(node, "labeled-loop-jump", preserveMember: true);
        _context.RecordFeatureUsage("break");
        _context.IncrementConverted();
        return new BreakStatementNode(GetTextSpan(node));
    }

    private StatementNode? ConvertGotoStatement(GotoStatementSyntax node)
    {
        _context.RecordFeatureUsage("goto");
        _context.IncrementConverted();

        if (node.CaseOrDefaultKeyword.IsKind(SyntaxKind.DefaultKeyword))
        {
            return new GotoStatementNode(GetTextSpan(node), "") { IsDefault = true };
        }

        if (node.CaseOrDefaultKeyword.IsKind(SyntaxKind.CaseKeyword))
        {
            var caseExpr = ConvertExpression(node.Expression!);
            return new GotoStatementNode(GetTextSpan(node), "") { CaseLabel = caseExpr };
        }

        var label = node.Expression?.ToString() ?? "";
        return new GotoStatementNode(GetTextSpan(node), label);
    }

    private StatementNode? ConvertLabeledStatement(LabeledStatementSyntax node)
    {
        // #1632 audit: the labeled statement itself is converted by ConvertStatementInto, after
        // the label. Reached any other way, it would be dropped, so the statement stays C#.
        if (node.Statement is not EmptyStatementSyntax)
            throw EscalateExpression(node, "labeled-statement");
        return ConvertLabel(node);
    }

    private LabelStatementNode ConvertLabel(LabeledStatementSyntax node)
    {
        _context.RecordFeatureUsage("labeled-statement");
        _context.IncrementConverted();
        var label = node.Identifier.Text;
        return new LabelStatementNode(GetTextSpan(node), label);
    }

    private StatementNode ConvertYieldStatement(YieldStatementSyntax node)
    {
        _context.RecordFeatureUsage("yield-return");
        _context.IncrementConverted();

        if (node.ReturnOrBreakKeyword.IsKind(SyntaxKind.BreakKeyword))
        {
            return new YieldBreakStatementNode(GetTextSpan(node));
        }

        var expr = node.Expression != null ? ConvertExpression(node.Expression) : null;
        return new YieldReturnStatementNode(GetTextSpan(node), expr);
    }

    private StatementNode ConvertLockStatement(LockStatementSyntax node)
    {
        _context.RecordFeatureUsage("lock-statement");
        _context.IncrementConverted();

        var id = _context.GenerateId("sync");
        var lockExpr = ConvertExpression(node.Expression);
        var bodyStatements = ConvertEmbeddedStatement(node.Statement);

        return new SyncBlockNode(GetTextSpan(node), id, lockExpr, bodyStatements);
    }

    private List<StatementNode> ConvertLockStatements(LockStatementSyntax node)
    {
        // Single-element list for backward compat with multi-statement dispatch
        return new List<StatementNode> { ConvertLockStatement(node) };
    }

    private StatementNode ConvertCheckedStatement(CheckedStatementSyntax node)
    {
        // Delegate to multi-statement version; return first element for backward compat
        var results = ConvertCheckedStatements(node);
        return results[0];
    }

    private List<StatementNode> ConvertCheckedStatements(CheckedStatementSyntax node)
    {
        _context.RecordFeatureUsage("checked-block");
        _context.IncrementConverted();

        var result = new List<StatementNode>();

        // Comment first (correct semantic order: annotation before body)
        var keyword = node.IsKind(SyntaxKind.CheckedStatement) ? "checked" : "unchecked";
        if (_context.ShouldPreserveCSharp)
        {
            result.Add(PreserveRawStatement(
                GetTextSpan(node), node.ToFullString(), "checked-block",
                $"{keyword} overflow block preserved verbatim",
                node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, node));
            return result;
        }
        _context.RecordLoss(
            ConversionLossKind.Dropped,
            "checked-block",
            $"{keyword} overflow semantics were stripped",
            node.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
        result.Add(new FallbackCommentNode(GetTextSpan(node), keyword, "checked-block",
            "Checked/unchecked semantics stripped; handle overflow manually if needed"));

        // Then body statements
        var bodyStatements = ConvertBlock(node.Block);
        result.AddRange(bodyStatements);

        return result;
    }

    /// <summary>
    /// Exhaustive compound-assignment operator mapping (#774). Returns null for
    /// operators Calor cannot represent (e.g. C# 11 <c>&gt;&gt;&gt;=</c>) — the
    /// caller must escalate to interop, never substitute.
    /// </summary>
    private static CompoundAssignmentOperator? MapCompoundAssignmentOperator(SyntaxKind kind) => kind switch
    {
        SyntaxKind.AddAssignmentExpression => CompoundAssignmentOperator.Add,
        SyntaxKind.SubtractAssignmentExpression => CompoundAssignmentOperator.Subtract,
        SyntaxKind.MultiplyAssignmentExpression => CompoundAssignmentOperator.Multiply,
        SyntaxKind.DivideAssignmentExpression => CompoundAssignmentOperator.Divide,
        SyntaxKind.ModuloAssignmentExpression => CompoundAssignmentOperator.Modulo,
        SyntaxKind.AndAssignmentExpression => CompoundAssignmentOperator.BitwiseAnd,
        SyntaxKind.OrAssignmentExpression => CompoundAssignmentOperator.BitwiseOr,
        SyntaxKind.ExclusiveOrAssignmentExpression => CompoundAssignmentOperator.BitwiseXor,
        SyntaxKind.LeftShiftAssignmentExpression => CompoundAssignmentOperator.LeftShift,
        SyntaxKind.RightShiftAssignmentExpression => CompoundAssignmentOperator.RightShift,
        SyntaxKind.CoalesceAssignmentExpression => CompoundAssignmentOperator.NullCoalesce,
        _ => null
    };

    /// <summary>
    /// The parts of an assignment target that C# evaluates before the right-hand side: the
    /// receiver of a member, or the receiver and arguments of an element access. A target with no
    /// receiver (a local, a parameter, a member of <c>this</c> or of a type, or a field path of
    /// such a struct variable) names a fixed location and has no parts.
    /// </summary>
    private sealed class AssignmentTargetParts
    {
        public required ExpressionSyntax Target { get; init; }
        public ExpressionSyntax? Receiver { get; init; }
        // False for a value-type receiver: a copy in a temp would not be the same storage.
        public bool ReceiverCapturable { get; init; }
        public IReadOnlyList<ExpressionSyntax>? Arguments { get; init; }
        // Members applied after the receiver or element, outermost last (`r.A.B` → A, B).
        public IReadOnlyList<string> Path { get; init; } = [];
        public bool HasParts => Receiver != null;
    }

    /// <summary>
    /// #1633: splits an assignment target into the parts C# evaluates before the right-hand
    /// side. Returns null for a shape this lowering does not model.
    /// </summary>
    private AssignmentTargetParts? DecomposeAssignmentTarget(ExpressionSyntax left)
    {
        var model = _semanticModel!;
        var target = Unparen(left);
        var path = new List<string>();
        var current = target;
        while (true)
        {
            // Codex round 2: a ref-returning property or indexer is a location the lowering cannot
            // hold; reading and writing it would run its getter twice.
            if (model.GetSymbolInfo(current).Symbol is IPropertySymbol { ReturnsByRef: true }
                or IPropertySymbol { ReturnsByRefReadonly: true })
                return null;
            switch (current)
            {
                case IdentifierNameSyntax:
                case ThisExpressionSyntax:
                case BaseExpressionSyntax:
                    return new AssignmentTargetParts { Target = target };
                case MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression } member:
                {
                    var receiver = Unparen(member.Expression);
                    if (receiver is ThisExpressionSyntax or BaseExpressionSyntax
                        || model.GetSymbolInfo(receiver).Symbol is INamedTypeSymbol or INamespaceSymbol)
                        return new AssignmentTargetParts { Target = target };
                    path.Insert(0, member.Name.Identifier.ValueText);
                    var receiverType = model.GetTypeInfo(receiver).Type;
                    if (receiverType is null || receiverType.TypeKind == TypeKind.Error)
                        return null;
                    // A struct variable's member is part of the variable: keep peeling until the
                    // reference (or fixed variable) that locates it.
                    if (receiverType.IsValueType)
                    {
                        current = receiver;
                        continue;
                    }
                    return new AssignmentTargetParts
                    {
                        Target = target,
                        Receiver = receiver,
                        ReceiverCapturable = receiverType.IsReferenceType,
                        Path = path,
                    };
                }
                // Codex round 2: an argument converted by a user-defined operator would run that
                // operator again for each evaluation of the rebuilt target.
                case ElementAccessExpressionSyntax element
                    when element.ArgumentList.Arguments.All(argument =>
                        argument.NameColon == null && argument.RefKindKeyword.IsKind(SyntaxKind.None)
                        && !HasEffectfulConversion(argument.Expression) && !IsDynamicTyped(argument.Expression)):
                {
                    var receiverType = model.GetTypeInfo(element.Expression).Type;
                    if (receiverType is null || receiverType.TypeKind == TypeKind.Error)
                        return null;
                    return new AssignmentTargetParts
                    {
                        Target = target,
                        Receiver = Unparen(element.Expression),
                        ReceiverCapturable = receiverType.IsReferenceType,
                        Arguments = element.ArgumentList.Arguments.Select(argument => argument.Expression).ToList(),
                        Path = path,
                    };
                }
                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// #1633/#1634: converts an assignment statement: simple (<paramref name="op"/> null), compound,
    /// or <c>++</c>/<c>--</c> (<paramref name="right"/> null). C# evaluates the target's receiver and
    /// arguments first, once, then (for a compound operator) reads the target, then runs the
    /// right-hand side, then stores the value converted to the target's type. The lowering keeps
    /// that order when the right-hand side hoists statements, binds a receiver or argument that
    /// would otherwise run twice or after those statements to a temp (<c>§B{_asgN}</c>), and casts
    /// a compound result back to a small integral target (<c>b = (byte)(b + 10)</c>). A shape it
    /// cannot keep faithful stays C# (<c>compound-assignment-order</c>).
    /// </summary>
    private StatementNode ConvertAssignmentStatement(
        ExpressionSyntax site, ExpressionSyntax left, CompoundAssignmentOperator? op,
        ExpressionSyntax? right, TextSpan span)
    {
        ExpressionNode ConvertRight() => right != null ? ConvertExpression(right) : new IntLiteralNode(span, 1);
        if (_semanticModel == null || site.SyntaxTree != _semanticModel.SyntaxTree)
        {
            var plainTarget = ConvertExpression(left);
            var plainValue = ConvertRight();
            return op is { } plainOperator
                ? new CompoundAssignmentStatementNode(span, plainTarget, plainOperator, plainValue)
                : new AssignmentStatementNode(span, plainTarget, plainValue);
        }

        // 0.30: `e += h` / `e -= h` on an event calls its add/remove accessor; native Calor has
        // no subscription statement, so it stays C#.
        if (_semanticModel.GetOperation(site) is Microsoft.CodeAnalysis.Operations.IEventAssignmentOperation)
            throw EscalateExpression(site, "event-subscription");
        // Codex round 2: a user-defined ++/-- (or a C# 14 instance compound operator such as
        // `operator +=`) is not `x = x + 1`; the lowering would call a different operator.
        if (UsesUserDefinedUpdateOperator(site))
            throw EscalateExpression(site, "compound-assignment-order");
        // Codex round 3: a dynamic compound assignment binds its operator and its conversion back
        // to the target at run time; `t = t op v` would bind a different conversion.
        if (op != null && (IsDynamicTyped(left) || right != null && IsDynamicTyped(right)
                || _semanticModel.GetOperation(site) is Microsoft.CodeAnalysis.Operations.IDynamicMemberReferenceOperation))
            throw EscalateExpression(site, "compound-assignment-order");
        var castType = op is { } castOperator && castOperator != CompoundAssignmentOperator.NullCoalesce
            ? NarrowingCastType(site, left) : null;
        var parts = DecomposeAssignmentTarget(left);
        var allParts = parts is { HasParts: true }
            ? new[] { parts.Receiver! }.Concat(parts.Arguments ?? []).ToList()
            : new List<ExpressionSyntax>();
        // A target this lowering does not model converts as before only when nothing in it can
        // run twice or out of order; otherwise the statement stays C#.
        if (parts == null)
        {
            var anyEffect = !IsInertExpression(left) && op != null;
            if (anyEffect)
                throw EscalateExpression(site, "compound-assignment-order");
        }

        // The target first: a fixed location converts as itself; a receiver and its arguments
        // convert one by one so they can be bound to temps below.
        ExpressionNode? targetNode = null;
        var partNodes = new List<ExpressionNode>();
        // Where each part's own hoisted statements end, and whether it hoisted anything observable.
        var partMarks = new List<int>();
        var partHoisted = new List<bool>();
        if (parts is { HasParts: true })
        {
            foreach (var (part, index) in allParts.Select((part, index) => (part, index)))
            {
                var start = _pendingStatements.Count;
                partNodes.Add(index == 0
                    ? ConvertExpression(part)
                    : ConvertInPlace(part, always: allParts.Count > 2));
                partMarks.Add(_pendingStatements.Count);
                partHoisted.Add(HoistsHaveEffects(start));
            }
        }
        else
        {
            targetNode = ConvertExpression(left);
        }

        // ??= runs its right-hand side only when the target is null: lowered to an `if` whose
        // body holds whatever the right-hand side hoists, unless `x = x ?? v` is exact (a
        // variable or field target, nothing hoisted).
        if (op == CompoundAssignmentOperator.NullCoalesce)
            return ConvertCoalesceAssignment(site, left, right!, span, parts, allParts, partNodes, partMarks, partHoisted, targetNode);

        var mark = _pendingStatements.Count;
        var value = ConvertRight();
        // #1677: the Calor emitter also hoists parts of the value ahead of the statement (a §NEW
        // argument with a call, the call under a member access); those run after every hoist
        // here, so they count as hoisted too.
        var rightHoisted = HoistsHaveEffects(mark) || EmitterMayHoist(value);
        // Codex round 1: a range or index-from-end bound with a call is hoisted by the emitter
        // only in some positions, and parses as extra call arguments in others; it stays C#.
        if (rightHoisted && HasMarkerRangeBound(value))
            throw EscalateExpression(site, "compound-assignment-order");
        // Codex round 3: a target that is neither a fixed location nor decomposed into parts (a
        // ref-returning property, an index with a user-defined conversion) is evaluated where it
        // stands, after whatever the right-hand side hoisted.
        if (parts == null && rightHoisted && !IsInertExpression(left))
            throw EscalateExpression(site, "compound-assignment-order");
        // Codex round 2: C# converts the read (`x` in `x += F().N()`) to the operator's operand type
        // before the right-hand side; a temp holding the unconverted read would convert it after the
        // hoisted statements, so a user-defined input conversion stays C#.
        if (rightHoisted && _semanticModel.GetOperation(site)
                is Microsoft.CodeAnalysis.Operations.ICompoundAssignmentOperation { InConversion.IsUserDefined: true })
            throw EscalateExpression(site, "compound-assignment-order");
        // #1677 (F): a field of a struct reached through a reference or an array element
        // (`h.s.X = …`, `a[i].X = …`) is located before the right-hand side runs, so a null
        // receiver or a bad index throws before it. A simple store's location is only computed
        // after the hoisted statements; a compound read is bound ahead of them and throws first.
        if (op == null && rightHoisted && parts is { HasParts: true }
            && (parts.Arguments == null ? parts.Path.Count > 1 : parts.Path.Count > 0))
            throw EscalateExpression(site, "compound-assignment-order");
        // Codex round 1: the same for a struct field of another type's static field (`H.s.X = …`):
        // locating it runs H's static constructor before the right-hand side.
        if (op == null && rightHoisted && IsStaticStructFieldPath(left))
            throw EscalateExpression(site, "compound-assignment-order");
        var rightSyntax = right != null ? new List<ExpressionSyntax> { right } : new List<ExpressionSyntax>();

        var bound = 0;
        if (parts is { HasParts: true })
        {
            bound = BindTargetParts(site, span, parts, allParts, partNodes, partMarks, partHoisted,
                rightSyntax, compound: op != null, rightHoisted);
            targetNode = AssembleAssignmentTarget(parts, partNodes, span);
        }

        if (op is not { } compound)
            return new AssignmentStatementNode(span, targetNode!, value);

        // A compound read happens before the right-hand side: if that hoisted statements, the
        // read is bound to a temp ahead of them (after the target's parts).
        ExpressionNode read = targetNode!;
        if (rightHoisted)
        {
            var temp = _context.GenerateId("_asg");
            _pendingStatements.Insert(mark + bound,
                new BindStatementNode(span, temp, null, false, targetNode!, new AttributeCollection()));
            read = new ReferenceNode(span, temp);
            bound++;
        }

        // 0.30: native Calor has no compound-assignment statement (the retired §ASSIGN form
        // printed one), so a shape that cannot be lowered to `set t (t op v)` stays C#. When no
        // part was bound, the lowering evaluates the target twice: that is faithful for a fixed
        // variable, and for a receiver and arguments that are all inert (C# evaluates them, and
        // the read, before the right-hand side in both forms).
        if (bound == 0 && castType == null && !CanLowerPrimitiveVariableUpdate(site,
                reevaluableParts: parts is { HasParts: true } && allParts.All(IsInertExpression)))
            throw EscalateExpression(site, "compound-assignment-order");

        ExpressionNode result = new BinaryOperationNode(span, ToBinaryOperator(compound), read, value);
        if (castType != null)
            result = new TypeOperationNode(span, TypeOp.Cast, result, castType);
        return new AssignmentStatementNode(span, targetNode!, result);
    }

    private bool CanLowerPrimitiveVariableUpdate(ExpressionSyntax site, bool reevaluableParts = false)
    {
        // decimal arithmetic binds decimal's own static operator; `t = t op v` binds the same one.
        static bool BuiltIn(IMethodSymbol? method) =>
            method == null || method.ContainingType.SpecialType == SpecialType.System_Decimal;
        var target = _semanticModel?.GetOperation(site) switch
        {
            Microsoft.CodeAnalysis.Operations.ICompoundAssignmentOperation
                { InConversion.IsUserDefined: false, OutConversion.IsIdentity: true } assignment
                when BuiltIn(assignment.OperatorMethod)
                => assignment.Target,
            Microsoft.CodeAnalysis.Operations.IIncrementOrDecrementOperation increment
                when BuiltIn(increment.OperatorMethod) => increment.Target,
            _ => null
        };
        var fixedVariable = reevaluableParts && target != null || target switch
        {
            Microsoft.CodeAnalysis.Operations.ILocalReferenceOperation local => local.Local.RefKind == RefKind.None,
            Microsoft.CodeAnalysis.Operations.IParameterReferenceOperation parameter =>
                parameter.Parameter.RefKind is RefKind.None or RefKind.Ref or RefKind.Out,
            Microsoft.CodeAnalysis.Operations.IFieldReferenceOperation field => field.Field.IsStatic
                || field.Field.ContainingType.IsReferenceType
                    && field.Instance is Microsoft.CodeAnalysis.Operations.IInstanceReferenceOperation
                    { ReferenceKind: Microsoft.CodeAnalysis.Operations.InstanceReferenceKind.ContainingTypeInstance }
                || IsValueTypeVariable(field.Instance),
            // A non-indexed property of a type or of `this` (a class): `P op= v` and
            // `P = P op v` both get P, evaluate v, then set P, with no receiver to re-evaluate.
            Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation property =>
                property.Arguments.Length == 0
                && (property.Property.IsStatic
                    || property.Property.ContainingType.IsReferenceType
                        && property.Instance is Microsoft.CodeAnalysis.Operations.IInstanceReferenceOperation
                        { ReferenceKind: Microsoft.CodeAnalysis.Operations.InstanceReferenceKind.ContainingTypeInstance }),
            _ => false
        };
        // A field of a struct held in a local or by-value parameter (`s.X`, `s.Inner.X`) is
        // itself a variable: both forms locate the same storage and read it before the
        // right-hand side runs, with no receiver value to re-evaluate. So is a field of `this`
        // inside a struct's own member (`Value += 1`): `this` is then a reference to the
        // instance's storage, not a copy, and evaluating it again has no effect.
        static bool IsValueTypeVariable(Microsoft.CodeAnalysis.IOperation? instance) => instance switch
        {
            Microsoft.CodeAnalysis.Operations.IInstanceReferenceOperation
                { ReferenceKind: Microsoft.CodeAnalysis.Operations.InstanceReferenceKind.ContainingTypeInstance } self =>
                self.Type?.IsValueType == true,
            Microsoft.CodeAnalysis.Operations.ILocalReferenceOperation local =>
                local.Local.RefKind == RefKind.None && local.Type?.IsValueType == true,
            Microsoft.CodeAnalysis.Operations.IParameterReferenceOperation parameter =>
                parameter.Parameter.RefKind == RefKind.None && parameter.Type?.IsValueType == true,
            Microsoft.CodeAnalysis.Operations.IFieldReferenceOperation { Field.IsStatic: false } inner =>
                inner.Type?.IsValueType == true && IsValueTypeVariable(inner.Instance),
            _ => false
        };
        return fixedVariable && target?.Type?.SpecialType is
            SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or
            SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or
            SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Char or
            SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_String or
            SpecialType.System_Decimal;
    }

    /// <summary>
    /// #1633: binds the target's parts that PartsToCapture selects to temps (<c>§B{_asgN}</c>),
    /// each right after the statements its own conversion hoisted, so the parts keep C#'s order.
    /// Returns how many statements were inserted.
    /// </summary>
    private int BindTargetParts(ExpressionSyntax site, TextSpan span, AssignmentTargetParts parts,
        IReadOnlyList<ExpressionSyntax> allParts, List<ExpressionNode> partNodes, IReadOnlyList<int> partMarks,
        IReadOnlyList<bool> partHoisted, IReadOnlyList<ExpressionSyntax> right, bool compound, bool rightHoisted)
    {
        var capture = PartsToCapture(allParts, right, compound, rightHoisted, partHoisted);
        if (capture[0] && !parts.ReceiverCapturable)
            throw EscalateExpression(site, "compound-assignment-order");
        var bound = 0;
        // Last part first, so the earlier insertion points stay valid.
        for (var k = allParts.Count - 1; k >= 0; k--)
        {
            if (!capture[k])
                continue;
            var temp = _context.GenerateId("_asg");
            _pendingStatements.Insert(partMarks[k],
                new BindStatementNode(span, temp, null, false, partNodes[k], new AttributeCollection()));
            partNodes[k] = new ReferenceNode(GetTextSpan(allParts[k]), temp);
            bound++;
        }
        return bound;
    }

    // #1677 (Codex round 1): `H.s.X` — a member of a struct reached through a static field of a
    // type whose initializer this code has not necessarily run.
    private bool IsStaticStructFieldPath(ExpressionSyntax left)
    {
        var model = _semanticModel!;
        var current = Unparen(left);
        var peeled = false;
        while (current is MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression } member
               && model.GetTypeInfo(member.Expression).Type is { IsValueType: true }
               && model.GetSymbolInfo(member.Expression).Symbol is not INamedTypeSymbol)
        {
            current = Unparen(member.Expression);
            peeled = true;
        }
        return peeled && model.GetSymbolInfo(current).Symbol is IFieldSymbol { IsStatic: true, IsConst: false } field
            && !IsEnclosingType(field.ContainingType, current);
    }

    private bool IsDynamicTyped(ExpressionSyntax expression)
        => _semanticModel!.GetTypeInfo(expression).Type is { TypeKind: TypeKind.Dynamic }
            || _semanticModel.GetConversion(expression).IsDynamic
            || expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>()
                .Any(node => _semanticModel.GetTypeInfo(node).Type is { TypeKind: TypeKind.Dynamic });

    /// <summary>
    /// Codex round 2: whether a compound assignment or ++/-- binds to a user-defined operator that
    /// performs the update itself (<c>operator ++</c>, or a C# 14 instance <c>operator +=</c>).
    /// </summary>
    private bool UsesUserDefinedUpdateOperator(ExpressionSyntax site) => _semanticModel?.GetOperation(site) switch
    {
        Microsoft.CodeAnalysis.Operations.IIncrementOrDecrementOperation { OperatorMethod: not null } => true,
        Microsoft.CodeAnalysis.Operations.ICompoundAssignmentOperation { OperatorMethod: { } method } =>
            method.Name.EndsWith("Assignment", StringComparison.Ordinal) || !method.IsStatic,
        _ => false,
    };

    /// <summary>
    /// Codex round 2: whether evaluating this node (not its operands) can call user code or throw,
    /// so moving a hoisted statement ahead of it is observable: calls, creations, updates, element
    /// and member accesses (null references, getters), user-defined or checked operators, integer
    /// division, and conversions that are explicit or user-defined.
    /// </summary>
    private bool MayActOrThrow(ExpressionSyntax node)
    {
        var model = _semanticModel!;
        // Codex round 3: the conversion applied to the node in its context (an implicit
        // user-defined operator on an operand), and anything dynamic, run code too.
        if (HasEffectfulConversion(node))
            return true;
        switch (node)
        {
            case InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax
                or AssignmentExpressionSyntax or AwaitExpressionSyntax or ConditionalAccessExpressionSyntax
                or ElementAccessExpressionSyntax or ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax
                or SwitchExpressionSyntax or ThrowExpressionSyntax or QueryExpressionSyntax
                or InterpolatedStringExpressionSyntax:
                return true;
            case PostfixUnaryExpressionSyntax:
                return true;
            case PrefixUnaryExpressionSyntax prefix:
                return prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                    || model.GetOperation(prefix) is not Microsoft.CodeAnalysis.Operations.IUnaryOperation { OperatorMethod: null, IsChecked: false };
            case BinaryExpressionSyntax binary:
                if (binary.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression)
                    return false;
                return model.GetOperation(binary) is not Microsoft.CodeAnalysis.Operations.IBinaryOperation
                    {
                        OperatorMethod: null, IsChecked: false
                    } operation
                    || operation.OperatorKind is Microsoft.CodeAnalysis.Operations.BinaryOperatorKind.Divide
                        or Microsoft.CodeAnalysis.Operations.BinaryOperatorKind.Remainder
                    // String concatenation calls ToString on its operands.
                    || operation.LeftOperand.Type?.SpecialType is not (SpecialType.System_Boolean or SpecialType.System_Char
                        or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16
                        or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
                        or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single
                        or SpecialType.System_Double) && operation.LeftOperand.Type?.TypeKind != TypeKind.Enum
                        && binary.Kind() is not (SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression);
            case CastExpressionSyntax cast:
                // The cast's own conversion (Codex round 3), not the one applied to its result.
                return model.GetOperation(cast) is not Microsoft.CodeAnalysis.Operations.IConversionOperation
                    {
                        OperatorMethod: null, Conversion: { IsImplicit: true, IsUserDefined: false }
                    };
            case MemberAccessExpressionSyntax member:
                return model.GetSymbolInfo(member).Symbol switch
                {
                    INamedTypeSymbol or INamespaceSymbol or IMethodSymbol or IFieldSymbol { IsConst: true } => false,
                    // Reading another type's static field can run (and fail) its type initializer.
                    IFieldSymbol { IsStatic: true } field => !IsEnclosingType(field.ContainingType, member),
                    _ => true,
                };
            case IdentifierNameSyntax identifier:
                return model.GetSymbolInfo(identifier).Symbol switch
                {
                    IPropertySymbol or IEventSymbol => true,
                    IFieldSymbol { IsStatic: true, IsConst: false } field => !IsEnclosingType(field.ContainingType, identifier),
                    _ => false,
                };
            default:
                return false;
        }
    }

    // Codex round 3: a user-defined or dynamic conversion of the node, or a dynamic operation.
    private bool HasEffectfulConversion(ExpressionSyntax node)
    {
        var model = _semanticModel!;
        if (model.GetTypeInfo(node).Type is { TypeKind: TypeKind.Dynamic })
            return node is not (IdentifierNameSyntax or LiteralExpressionSyntax)
                || model.GetConversion(node) is { IsIdentity: false };
        var conversion = model.GetConversion(node);
        return conversion.IsUserDefined || conversion.IsDynamic;
    }

    // A static field of the type whose code is running here has been initialized.
    // #1677 (B): only the innermost type. Code in a nested type runs without initializing its
    // enclosing types, so reading an outer type's static field can still run its static
    // constructor.
    private bool IsEnclosingType(INamedTypeSymbol? type, SyntaxNode at)
        => type != null && SymbolEqualityComparer.Default.Equals(
            _semanticModel!.GetEnclosingSymbol(at.SpanStart)?.ContainingType, type);

    /// <summary>
    /// #1633: whether the statements hoisted since <paramref name="mark"/> can do anything
    /// observable. Binding a lambda or a literal to a temp cannot, so it may run before the
    /// target's parts.
    /// </summary>
    private bool HoistsHaveEffects(int mark, int? end = null) => _pendingStatements.Skip(mark)
        .Take((end ?? _pendingStatements.Count) - mark).Any(statement =>
        statement is not BindStatementNode
        {
            Initializer: LambdaExpressionNode or IntLiteralNode or StringLiteralNode or BoolLiteralNode
                or FloatLiteralNode or DecimalLiteralNode
        });

    /// <summary>
    /// Whether ordinary expression emission moves work ahead of its statement.
    /// Probe the emitter itself so its in-place rendering boundaries stay authoritative.
    /// </summary>
    private static bool EmitterMayHoist(ExpressionNode? node)
    {
        return node != null && CalorEmitter.HoistsInExpression(node);
    }

    // #1677 (Codex round 1): a §RANGE or index-from-end bound that is a call or another marker.
    private static bool HasMarkerRangeBound(ExpressionNode? node)
    {
        static bool Walk(AstNode n) => n is not LambdaExpressionNode
            && (n is RangeExpressionNode or IndexFromEndNode
                    && Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(n)
                        .Any(child => child is not (ReferenceNode or IntLiteralNode))
                || Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(n).Any(Walk));
        return node != null && Walk(node);
    }

    /// <summary>
    /// #1677 (E): whether creating this collection runs no user code: a
    /// <c>System.Collections.Generic</c> creation whose constructor arguments and initializer elements are all constants (so <c>Add</c> hashes or
    /// compares only built-in values). Such a <c>_putVal</c> hoist cannot change the receiver or
    /// key, or be passed by their conversions.
    /// </summary>
    private bool IsConstantCollection(ExpressionSyntax right)
    {
        var model = _semanticModel!;
        bool Constant(ExpressionSyntax expression) => model.GetConstantValue(expression).HasValue
            && !HasEffectfulConversion(expression);
        bool Element(ExpressionSyntax element) => element switch
        {
            InitializerExpressionSyntax complex => complex.Expressions.All(Constant),
            AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax access } indexed =>
                access.ArgumentList.Arguments.All(argument => Constant(argument.Expression)) && Constant(indexed.Right),
            _ => Constant(element),
        };
        return Unparen(right) is BaseObjectCreationExpressionSyntax creation
            && model.GetTypeInfo(creation).Type?.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic"
            && !HasEffectfulConversion(right)
            && (creation.ArgumentList?.Arguments.All(argument => Constant(argument.Expression)) ?? true)
            && (creation.Initializer?.Expressions.All(Element) ?? true);
    }

    /// <summary>
    /// #1633: which of a target's parts (receiver, then arguments) must be bound to a temp before
    /// the statement. A part with an effect would run twice in a compound's read and store, and
    /// any part except a fixed one would run after statements the right-hand side hoists. A part
    /// bound to a temp moves ahead of earlier parts, so each earlier part that another part's
    /// effect could change is bound too, keeping their order.
    /// </summary>
    private bool[] PartsToCapture(IReadOnlyList<ExpressionSyntax> parts, IReadOnlyList<ExpressionSyntax> right,
        bool compound, bool rightHoisted, IReadOnlyList<bool> partHoisted)
    {
        var capture = new bool[parts.Count];
        for (var k = parts.Count - 1; k >= 0; k--)
        {
            var later = parts.Skip(k + 1).Concat(right).ToList();
            // A later part bound to a temp, or one whose conversion hoisted statements, runs
            // before this part's inline evaluation.
            var laterCaptured = capture.Skip(k + 1).Any(c => c) || partHoisted.Skip(k + 1).Any(h => h);
            capture[k] = compound && !IsInertExpression(parts[k])
                || (rightHoisted || laterCaptured) && !IsFixedValue(parts[k], later);
        }
        return capture;
    }

    // #1633: rebuilds a decomposed target from its (possibly bound) parts.
    // Each rebuilt node keeps the span of the source expression it stands for.
    private ExpressionNode AssembleAssignmentTarget(AssignmentTargetParts parts, List<ExpressionNode> partNodes, TextSpan span)
    {
        // The member accesses of the path, innermost first, and the element access below them.
        var members = new List<MemberAccessExpressionSyntax>();
        ExpressionSyntax current = parts.Target;
        while (members.Count < parts.Path.Count && current is MemberAccessExpressionSyntax member)
        {
            members.Insert(0, member);
            current = Unparen(member.Expression);
        }
        ExpressionNode node = partNodes[0];
        if (parts.Arguments is { } arguments)
        {
            var elementSpan = current is ElementAccessExpressionSyntax element ? GetTextSpan(element) : span;
            node = arguments.Count == 1
                ? new ArrayAccessNode(elementSpan, node, partNodes[1])
                : new MultiDimArrayAccessNode(elementSpan, node, partNodes.Skip(1).ToList());
        }
        for (var i = 0; i < parts.Path.Count; i++)
            node = new FieldAccessNode(i < members.Count ? GetTextSpan(members[i]) : span, node, parts.Path[i]);
        return node;
    }

    /// <summary>
    /// #1633 audit: <c>t ??= v</c>. C# reads <c>t</c> once and, only when it is null, runs
    /// <c>v</c> and stores it. <c>t = t ?? v</c> is exact for a local or parameter target when
    /// <c>v</c> hoists nothing (the store of an unchanged value is unobservable); otherwise the
    /// assignment becomes <c>if (!(t is object)) { hoisted; t = v; }</c>.
    /// </summary>
    private StatementNode ConvertCoalesceAssignment(ExpressionSyntax site, ExpressionSyntax left, ExpressionSyntax right,
        TextSpan span, AssignmentTargetParts? parts, IReadOnlyList<ExpressionSyntax> allParts,
        List<ExpressionNode> partNodes, IReadOnlyList<int> partMarks, IReadOnlyList<bool> partHoisted,
        ExpressionNode? targetNode)
    {
        var enclosing = _pendingStatements.ToList();
        _pendingStatements.Clear();
        ExpressionNode value;
        List<StatementNode> hoisted;
        try
        {
            value = ConvertExpression(right);
            hoisted = _pendingStatements.ToList();
        }
        finally
        {
            _pendingStatements.Clear();
            _pendingStatements.AddRange(enclosing);
        }

        var storage = _semanticModel!.GetSymbolInfo(Unparen(left)).Symbol is ILocalSymbol or IParameterSymbol;
        if (parts is { HasParts: false } && storage && hoisted.Count == 0)
            return new AssignmentStatementNode(span, targetNode!, new NullCoalesceNode(span, targetNode!, value));
        if (parts == null)
            throw EscalateExpression(site, "compound-assignment-order");

        if (parts.HasParts)
        {
            // The read in the condition and the store in the body are separate statements, and
            // the getter runs between them: every part that is not fixed is bound once, before
            // either (Codex round 1).
            BindTargetParts(site, span, parts, allParts, partNodes, partMarks, partHoisted,
                [right], compound: true, rightHoisted: true);
            targetNode = AssembleAssignmentTarget(parts, partNodes, span);
        }

        // A type test is null identity, not an overloaded equality operator.
        var isNull = new UnaryOperationNode(span, UnaryOperator.Not,
            new TypeOperationNode(span, TypeOp.Is, targetNode!, "object"));
        var body = new List<StatementNode>(hoisted) { new AssignmentStatementNode(span, targetNode!, value) };
        return new IfStatementNode(span, _context.GenerateId("if"), isNull, body,
            Array.Empty<ElseIfClauseNode>(), null, new AttributeCollection());
    }

    internal static BinaryOperator ToBinaryOperator(CompoundAssignmentOperator op) => op switch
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
        // #774: exhaustive; ??= is lowered separately.
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "No binary operator for this compound assignment")
    };

    /// <summary>
    /// #1634: the Calor type a compound assignment or <c>++</c>/<c>--</c> must cast its result to.
    /// C# converts <c>x op= y</c> as <c>x = (T)(x op y)</c> when the operator's result does not
    /// convert implicitly to <c>T</c> (a byte, sbyte, short, ushort or char target; a float target
    /// with a double operand; an int target with a long operand). Null when no cast applies. A
    /// nullable target is not lowered: Calor's cast would drop the <c>?</c> and throw on null.
    /// </summary>
    private string? NarrowingCastType(ExpressionSyntax site, ExpressionSyntax left)
    {
        var model = _semanticModel!;
        var type = model.GetTypeInfo(Unparen(left)).Type;
        var narrows = model.GetOperation(site) switch
        {
            // Only an existing explicit numeric conversion; with unresolved types Roslyn reports
            // no conversion at all, and the assignment converts as before.
            Microsoft.CodeAnalysis.Operations.ICompoundAssignmentOperation compound =>
                compound.OutConversion is { Exists: true, IsIdentity: false, IsImplicit: false }
                    && (compound.OutConversion.IsNumeric || compound.OutConversion.IsNullable),
            Microsoft.CodeAnalysis.Operations.IIncrementOrDecrementOperation =>
                IsSmallIntegral(type) || type is INamedTypeSymbol
                {
                    OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [var underlying]
                } && IsSmallIntegral(underlying),
            _ => false,
        };
        if (!narrows)
            return null;
        if (type is null || type.SpecialType is not (SpecialType.System_Byte or SpecialType.System_SByte
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char
                or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64
                or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double
                or SpecialType.System_Decimal))
            throw EscalateExpression(site, "compound-assignment-narrowing");
        return CalorTypeName(type, site.SpanStart);
    }

    private static bool IsSmallIntegral(ITypeSymbol? type) => type?.SpecialType is SpecialType.System_Byte
        or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char;

    /// <summary>
    /// #1633: whether evaluating an expression has no effect: a constant, <c>this</c>, a local,
    /// parameter or field read, an array element of such parts, and built-in operators and
    /// conversions over them. It may still throw (a null receiver, an index out of range); such
    /// an exception happens at the same point in the converted code.
    /// </summary>
    private bool IsInertExpression(ExpressionSyntax expression)
    {
        var model = _semanticModel!;
        // #1677 (C): a user-defined or dynamic conversion applied to any operand runs code; in
        // `a[k + 0]` it is `k`'s conversion to int, nested inside built-in arithmetic. Roslyn
        // reports a parenthesized operand's conversion on the parentheses.
        if (HasEffectfulConversion(expression))
            return false;
        expression = Unparen(expression);
        if (HasEffectfulConversion(expression))
            return false;
        if (model.GetConstantValue(expression).HasValue)
            return true;
        switch (expression)
        {
            case LiteralExpressionSyntax or ThisExpressionSyntax or BaseExpressionSyntax
                or DefaultExpressionSyntax or TypeOfExpressionSyntax or SizeOfExpressionSyntax:
                return true;
            case IdentifierNameSyntax:
                return model.GetSymbolInfo(expression).Symbol switch
                {
                    IFieldSymbol field => IsInitializedField(field, expression),
                    ILocalSymbol { RefKind: RefKind.None } or IParameterSymbol { RefKind: RefKind.None }
                        or INamedTypeSymbol or INamespaceSymbol => true,
                    _ => false,
                };
            case MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression } member:
                return model.GetSymbolInfo(member).Symbol is IFieldSymbol or INamedTypeSymbol or INamespaceSymbol
                    && (model.GetSymbolInfo(member).Symbol is not IFieldSymbol memberField
                        || IsInitializedField(memberField, member))
                    && (model.GetSymbolInfo(member.Expression).Symbol is INamedTypeSymbol or INamespaceSymbol
                        || IsInertExpression(member.Expression));
            case ElementAccessExpressionSyntax element:
                return model.GetTypeInfo(element.Expression).Type is IArrayTypeSymbol
                    && IsInertExpression(element.Expression)
                    && element.ArgumentList.Arguments.All(argument =>
                        argument.NameColon == null && argument.RefKindKeyword.IsKind(SyntaxKind.None)
                        && !HasEffectfulConversion(argument.Expression) && !IsDynamicTyped(argument.Expression)
                        && model.GetTypeInfo(argument.Expression).ConvertedType?.SpecialType is SpecialType.System_Int32
                            or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                        && IsInertExpression(argument.Expression));
            case BinaryExpressionSyntax binary:
                return model.GetOperation(binary) is Microsoft.CodeAnalysis.Operations.IBinaryOperation { OperatorMethod: null } operation
                    // Codex round 1: string concatenation calls ToString on an operand that is
                    // not a string, a built-in numeric, bool or char, or an enum.
                    && (operation.Type?.SpecialType != SpecialType.System_String
                        || new[] { operation.LeftOperand, operation.RightOperand }.All(operand =>
                            operand.Type?.SpecialType is SpecialType.System_String or SpecialType.System_Boolean
                                or SpecialType.System_Char or SpecialType.System_SByte or SpecialType.System_Byte
                                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32
                                or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                                or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal
                            || operand.Type?.TypeKind == TypeKind.Enum))
                    && IsInertExpression(binary.Left) && IsInertExpression(binary.Right);
            case PrefixUnaryExpressionSyntax unary when unary.Kind() is SyntaxKind.UnaryMinusExpression
                or SyntaxKind.UnaryPlusExpression or SyntaxKind.LogicalNotExpression or SyntaxKind.BitwiseNotExpression:
                return model.GetOperation(unary) is Microsoft.CodeAnalysis.Operations.IUnaryOperation { OperatorMethod: null }
                    && IsInertExpression(unary.Operand);
            case CastExpressionSyntax cast:
                return model.GetOperation(cast) is Microsoft.CodeAnalysis.Operations.IConversionOperation { OperatorMethod: null }
                    && IsInertExpression(cast.Expression);
            default:
                return false;
        }
    }

    // #1677 (Codex round 1): reading a static field of another source type can run its static
    // constructor; a metadata type's initializer runs no user code.
    private bool IsInitializedField(IFieldSymbol field, SyntaxNode at)
        => !field.IsStatic || field.IsConst || IsEnclosingType(field.ContainingType, at)
            || field.ContainingType.DeclaringSyntaxReferences.Length == 0;

    /// <summary>
    /// #1633: whether a part's value cannot change while the rest of the statement runs: a
    /// constant, <c>this</c>, or a by-value local or parameter that no lambda or local function
    /// captures and that <paramref name="later"/> does not write.
    /// </summary>
    private bool IsFixedValue(ExpressionSyntax expression, IReadOnlyList<ExpressionSyntax> later)
    {
        var model = _semanticModel!;
        expression = Unparen(expression);
        if (model.GetConstantValue(expression).HasValue
            || expression is LiteralExpressionSyntax or ThisExpressionSyntax or BaseExpressionSyntax or TypeOfExpressionSyntax)
            return true;
        if (expression is not IdentifierNameSyntax
            || model.GetSymbolInfo(expression).Symbol is not { } symbol
            || symbol is not (ILocalSymbol { RefKind: RefKind.None } or IParameterSymbol { RefKind: RefKind.None }))
            return false;
        return !IsCapturedVariable(symbol) && !later.Any(part => WritesVariable(part, symbol));
    }

    private List<ExpressionNode> ConvertOrderedExpressions(
        IEnumerable<ExpressionSyntax> expressions, bool stageComplexArguments = false, bool inPlace = false,
        bool captureBeforeUpdates = false)
    {
        var syntax = expressions.ToArray();
        var converted = new List<ExpressionNode>(syntax.Length);
        var savedOperands = _evaluatedOperands;
        if (captureBeforeUpdates)
            _evaluatedOperands = savedOperands == null ? [] : new(savedOperands);
        try
        {
            for (var index = 0; index < syntax.Length; index++)
            {
                var mark = _pendingStatements.Count;
                var value = inPlace ? ConvertInPlace(syntax[index], always: true) : ConvertExpression(syntax[index]);
                if (HoistsHaveEffects(mark) || !inPlace
                    && !(stageComplexArguments && IsComplexArgument(value)) && EmitterMayHoist(value))
                {
                    for (var earlier = 0; earlier < index; earlier++)
                        RequireFixedEarlierOperand(syntax[earlier], converted[earlier], syntax[index..]);
                }
                // Ref aliases and address-sensitive operands retain their existing preservation boundary.
                if (captureBeforeUpdates && syntax.Skip(index + 1).Any(ContainsUpdateExpression)
                    && _semanticModel != null && syntax[index].SyntaxTree == _semanticModel.SyntaxTree
                    && _semanticModel.GetOperation(syntax[index]) is
                        Microsoft.CodeAnalysis.Operations.ILocalReferenceOperation { Local.RefKind: RefKind.None }
                        or Microsoft.CodeAnalysis.Operations.IParameterReferenceOperation { Parameter.RefKind: RefKind.None }
                        or Microsoft.CodeAnalysis.Operations.IFieldReferenceOperation { Field.IsStatic: true })
                    value = CaptureEvaluatedOperand(syntax[index], value);
                converted.Add(value);
            }
            return converted;
        }
        finally
        {
            if (captureBeforeUpdates)
                _evaluatedOperands = savedOperands;
        }
    }

    private static bool ContainsUpdateExpression(SyntaxNode expression) =>
        expression.DescendantNodesAndSelf(node => node is not AnonymousFunctionExpressionSyntax)
            .Any(node => node.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PostIncrementExpression
                or SyntaxKind.PreDecrementExpression or SyntaxKind.PostDecrementExpression);

    private ExpressionNode CaptureEvaluatedOperand(ExpressionSyntax operand, ExpressionNode? value = null)
    {
        if (_semanticModel == null || operand.SyntaxTree != _semanticModel.SyntaxTree)
            throw EscalateExpression(operand, "compound-assignment-order");
        var info = _semanticModel.GetTypeInfo(operand);
        var type = info.ConvertedType ?? info.Type;
        if (type == null || type.IsAnonymousType || type.IsRefLikeType
            || type.TypeKind is TypeKind.Error or TypeKind.Dynamic)
            throw EscalateExpression(operand, "compound-assignment-order");
        var displayFormat = SymbolDisplayFormat.FullyQualifiedFormat
            .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted)
            .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        value ??= ConvertExpression(operand);
        var name = _context.GenerateId("_arrayOperand");
        _pendingStatements.Add(new BindStatementNode(GetTextSpan(operand), name,
            TypeMapper.CSharpToCalor(type.ToDisplayString(displayFormat)), false, value, new AttributeCollection()));
        (_evaluatedOperands ??= []).Add(operand);
        return new ReferenceNode(GetTextSpan(operand), name);
    }

    private void RequireFixedEarlierOperand(
        ExpressionSyntax expression, ExpressionNode converted, IReadOnlyList<ExpressionSyntax> later)
    {
        // An earlier operand already captured in a temp has been evaluated. A type/namespace
        // receiver evaluates nothing. Otherwise a later hoist may not overtake its read or conversion.
        if (converted is ReferenceNode reference
            && _pendingStatements.OfType<BindStatementNode>().Any(bind => bind.Name == reference.Name))
            return;
        // A generic-name receiver can only name a type, even without its project's metadata.
        if (expression is GenericNameSyntax && expression.Parent is MemberAccessExpressionSyntax member
            && ReferenceEquals(member.Expression, expression))
            return;
        if (_semanticModel != null && expression.SyntaxTree == _semanticModel.SyntaxTree
            && (_semanticModel.GetSymbolInfo(expression).Symbol is INamedTypeSymbol or INamespaceSymbol
                || !HasEffectfulConversion(expression) && IsFixedValue(expression, later)))
            return;
        throw EscalateExpression(expression, "compound-assignment-order");
    }

    private bool IsCapturedVariable(ISymbol variable)
    {
        var model = _semanticModel!;
        var scope = variable.ContainingSymbol?.DeclaringSyntaxReferences
            .FirstOrDefault(reference => reference.SyntaxTree == model.SyntaxTree)?.GetSyntax();
        if (scope == null)
            return true;
        return scope.DescendantNodes()
            .Where(node => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
            .Any(function => function.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Any(name => name.Identifier.ValueText == variable.Name
                    && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(name).Symbol, variable)));
    }

    private bool WritesVariable(SyntaxNode scope, ISymbol variable)
    {
        var model = _semanticModel!;
        bool Is(ExpressionSyntax target) => SymbolEqualityComparer.Default.Equals(
            model.GetSymbolInfo(Unparen(target)).Symbol, variable);
        return scope.DescendantNodesAndSelf().Any(node => node switch
        {
            AssignmentExpressionSyntax assignment => Is(assignment.Left)
                || assignment.Left is TupleExpressionSyntax tuple && tuple.Arguments.Any(argument => Is(argument.Expression)),
            PrefixUnaryExpressionSyntax prefix when prefix.Kind() is SyntaxKind.PreIncrementExpression
                or SyntaxKind.PreDecrementExpression => Is(prefix.Operand),
            PostfixUnaryExpressionSyntax postfix when postfix.Kind() is SyntaxKind.PostIncrementExpression
                or SyntaxKind.PostDecrementExpression => Is(postfix.Operand),
            ArgumentSyntax argument when !argument.RefKindKeyword.IsKind(SyntaxKind.None) => Is(argument.Expression),
            _ => false,
        });
    }

    /// <summary>
    /// Converts a bare ExpressionSyntax to a StatementNode.
    /// Used for for-loop initializers and incrementors which are expressions, not expression statements.
    /// </summary>
    private StatementNode? ConvertExpressionToStatement(ExpressionSyntax expr, TextSpan span)
    {
        if (expr is AssignmentExpressionSyntax assignment)
        {
            if (IsTupleAssignment(assignment))
                return ConvertTupleAssignmentStatement(assignment, span);
            if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
                return ConvertAssignmentStatement(assignment, assignment.Left, null, assignment.Right, span);
            // Compound assignments (+=, -=, etc.): #1633/#1634, as in ConvertExpressionStatement.
            var compOp = MapCompoundAssignmentOperator(assignment.Kind());
            if (compOp != null)
                return ConvertAssignmentStatement(assignment, assignment.Left, compOp.Value, assignment.Right, span);

            // #774: an unmapped compound assignment (e.g. >>>=) must never
            // silently degrade to a plain assignment — escalate to interop.
            throw EscalateExpression(assignment, "unsupported-compound-assignment");
        }
        // Handle i++, i--, ++i, --i as compound assignments
        if (expr is PostfixUnaryExpressionSyntax postfix
            && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression)))
        {
            var op = postfix.OperatorToken.IsKind(SyntaxKind.PlusPlusToken)
                ? CompoundAssignmentOperator.Add
                : CompoundAssignmentOperator.Subtract;
            return ConvertAssignmentStatement(postfix, postfix.Operand, op, null, span);
        }
        if (expr is PrefixUnaryExpressionSyntax prefix
            && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression)))
        {
            var op = prefix.OperatorToken.IsKind(SyntaxKind.PlusPlusToken)
                ? CompoundAssignmentOperator.Add
                : CompoundAssignmentOperator.Subtract;
            return ConvertAssignmentStatement(prefix, prefix.Operand, op, null, span);
        }
        // Handle throw expressions: set => throw new NotSupportedException()
        if (expr is ThrowExpressionSyntax throwExpr)
        {
            var exception = throwExpr.Expression != null ? ConvertExpression(throwExpr.Expression) : null;
            return new ThrowStatementNode(span, exception);
        }
        // Fallback: convert expression and wrap as a discarded bind
        var exprNode = ConvertExpression(expr);
        if (exprNode is CallExpressionNode call)
            return new CallStatementNode(span, call.Target, false, call.Arguments,
                new AttributeCollection(), call.ArgumentNames, call.ArgumentModifiers,
                typeArguments: call.TypeArguments);
        return new BindStatementNode(span, "_", null, false, exprNode, new AttributeCollection());
    }

    private StatementNode ConvertExpressionStatement(ExpressionStatementSyntax node)
    {
        var expr = node.Expression;
        _context.IncrementConverted();

        // Handle assignment expressions
        if (expr is AssignmentExpressionSyntax assignment)
        {
            if (IsTupleAssignment(assignment))
                return ConvertTupleAssignmentStatement(assignment, GetTextSpan(node));
            // Handle element access assignments (indexer assignments) - convert to collection operations
            if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                assignment.Left is ElementAccessExpressionSyntax elementAccess)
            {
                var collectionName = elementAccess.Expression.ToString();
                if (elementAccess.ArgumentList.Arguments.Count == 1)
                {
                    var keyMark = _pendingStatements.Count;
                    var indexOrKey = ConvertExpression(elementAccess.ArgumentList.Arguments[0].Expression);
                    var valueMark = _pendingStatements.Count;
                    var value = ConvertExpression(assignment.Right);
                    // Hoist block-level values that can't appear inline in §PUT/§SETIDX.
                    // #1677 (E): before the order checks below, which treat this hoist like any
                    // other the right-hand side made (`a[k] = new List<int> { F() }` runs F()
                    // ahead of the receiver and the key).
                    int? putValMark = null;
                    if (IsBlockLevelCollection(value))
                    {
                        putValMark = _pendingStatements.Count;
                        var tempName = _context.GenerateId("_putVal");
                        _pendingStatements.Add(new BindStatementNode(
                            GetTextSpan(assignment), tempName, null, false, value, new AttributeCollection()));
                        value = new ReferenceNode(GetTextSpan(assignment), tempName);
                    }
                    var keyHoisted = _pendingStatements.Skip(keyMark).Take(valueMark - keyMark)
                        .Any(statement => statement is not BindStatementNode { Initializer: LambdaExpressionNode });
                    var valueHoisted = (putValMark is { } putAt
                        ? HoistsHaveEffects(valueMark, putAt) || !IsConstantCollection(assignment.Right)
                        : HoistsHaveEffects(valueMark)) || EmitterMayHoist(value);
                    if (valueHoisted && HasMarkerRangeBound(value))
                        throw EscalateExpression(assignment, "compound-assignment-order");
                    if ((keyHoisted || valueHoisted) && _semanticModel != null
                        && assignment.SyntaxTree == _semanticModel.SyntaxTree)
                    {
                        // #1633 audit (Codex round 2): C# evaluates the collection, then the key, then
                        // the right-hand side. The collection is bound ahead of what the key or the
                        // right-hand side hoisted, and the key ahead of what the right-hand side
                        // hoisted, unless nothing they run can change them.
                        var receiver = Unparen(elementAccess.Expression);
                        var key = elementAccess.ArgumentList.Arguments[0].Expression;
                        // Codex round 3: a key converted by user code (or dynamically) converts
                        // where it is used, after the hoisted statements.
                        if (valueHoisted && (HasEffectfulConversion(key) || IsDynamicTyped(key)))
                            throw EscalateExpression(assignment, "compound-assignment-order");
                        var captureKey = valueHoisted && !IsFixedValue(key, [assignment.Right]);
                        var captureReceiver = receiver is not ThisExpressionSyntax
                            && !IsFixedValue(receiver, [key, assignment.Right]);
                        if (captureReceiver)
                        {
                            if (_semanticModel.GetTypeInfo(receiver).Type is not { IsReferenceType: true }
                                || !IsInertExpression(receiver))
                                throw EscalateExpression(assignment, "compound-assignment-order");
                            var receiverTemp = _context.GenerateId("_asg");
                            _pendingStatements.Insert(keyMark, new BindStatementNode(GetTextSpan(assignment), receiverTemp,
                                null, false, ConvertExpression(receiver), new AttributeCollection()));
                            collectionName = receiverTemp;
                            valueMark++;
                        }
                        if (captureKey)
                        {
                            var keyTemp = _context.GenerateId("_asg");
                            _pendingStatements.Insert(valueMark, new BindStatementNode(GetTextSpan(assignment), keyTemp,
                                null, false, indexOrKey, new AttributeCollection()));
                            indexOrKey = new ReferenceNode(GetTextSpan(assignment), keyTemp);
                        }
                    }
                    // Determine if this is a list (numeric index) or dictionary (key-based)
                    var firstArg = elementAccess.ArgumentList.Arguments[0].Expression;
                    if (firstArg is LiteralExpressionSyntax literal &&
                        literal.Kind() == SyntaxKind.NumericLiteralExpression)
                    {
                        // Numeric index - use CollectionSetIndexNode (§SETIDX)
                        _context.RecordFeatureUsage("collection-setindex");
                        return new CollectionSetIndexNode(
                            GetTextSpan(node),
                            collectionName,
                            indexOrKey,
                            value);
                    }
                    else
                    {
                        // String or other key - use DictionaryPutNode (§PUT)
                        _context.RecordFeatureUsage("dictionary-put");
                        return new DictionaryPutNode(
                            GetTextSpan(node),
                            collectionName,
                            indexOrKey,
                            value);
                    }
                }
            }

            // Check if this looks like an event subscription vs compound assignment
            // Event handlers typically use method references or lambdas, while compound
            // assignments use numeric/value expressions
            var rightIsHandler = assignment.Right is IdentifierNameSyntax ||
                                 assignment.Right is MemberAccessExpressionSyntax ||
                                 assignment.Right is LambdaExpressionSyntax;

            // Handle event subscription (+=) and unsubscription (-=) - only for event-like patterns
            if (rightIsHandler && LooksLikeEventTarget(assignment.Left))
            {
                // 0.30: native Calor has no subscription statement (the retired §SUB/§UNSUB
                // had no native successor), so the statement stays C#.
                if (assignment.IsKind(SyntaxKind.AddAssignmentExpression)
                    || assignment.IsKind(SyntaxKind.SubtractAssignmentExpression))
                {
                    return PreserveRawStatement(GetTextSpan(node), node.ToFullString(), "event-subscription",
                        $"Event subscription preserved as C#: {TruncateForMessage(node.ToString().Trim())}",
                        node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, node);
                }
            }

            // Compound assignments (+=, -=, *=, /=, %=, &=, |=, ^=, <<=, >>=, ??=).
            // #1633/#1634: the target is evaluated before the right-hand side, and once.
            if (MapCompoundAssignmentOperator(assignment.Kind()) is { } compoundOperator)
            {
                _context.RecordFeatureUsage(compoundOperator == CompoundAssignmentOperator.NullCoalesce
                    ? "null-coalescing-assignment"
                    : "compound-assignment");
                return ConvertAssignmentStatement(assignment, assignment.Left, compoundOperator,
                    assignment.Right, GetTextSpan(node));
            }

            // #774: only a simple assignment may emit §ASSIGN. Any compound
            // kind not handled above (e.g. >>>=) would silently drop its
            // operator — escalate the containing member to interop instead.
            if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
            {
                throw EscalateExpression(assignment, "unsupported-compound-assignment");
            }

            // #1633 audit: the target's receiver and arguments run before anything the
            // right-hand side hoists.
            return ConvertAssignmentStatement(assignment, assignment.Left, null,
                assignment.Right, GetTextSpan(node));
        }

        // Handle await expressions - create a bind statement with _ as the variable to discard result
        if (expr is AwaitExpressionSyntax awaitExpr)
        {
            _context.RecordFeatureUsage("async-await");
            var awaited = ConvertExpression(awaitExpr.Expression);
            var awaitNode = new AwaitExpressionNode(GetTextSpan(node), awaited, null);

            // Create a bind statement with discard pattern for await statements without assignment
            return new BindStatementNode(
                GetTextSpan(node),
                "_",
                null, // no type
                false, // not mutable
                awaitNode,
                new AttributeCollection());
        }

        // Handle invocation expressions (method calls)
        if (expr is InvocationExpressionSyntax invocation)
        {
            if (HasComputedCallTarget(invocation) || NeedsObliviousInstanceCallReceiver(invocation))
                return new ExpressionStatementNode(GetTextSpan(node), ConvertInvocationExpression(invocation));
            // #1677: where the statement's own conversion starts; the fallback below converts the
            // invocation again and must not keep the first conversion's hoists.
            var invocationMark = _pendingStatements.Count;
            var target = ConvertInvocationTarget(invocation);
            // #1677 (Codex round 1): the receiver's hoists come first; C# evaluates the receiver
            // before the arguments.
            // Handle complex targets that need hoisting (element access, chained calls, new-then-call)
            if (invocation.Expression is MemberAccessExpressionSyntax stmtMemberAccess)
            {
                var stmtMethodName = stmtMemberAccess.Name.Identifier.Text;
                var stmtSpan = GetTextSpan(node);

                // Hoist indexer-then-call: dict["key"].Method() → temp = dict["key"]; temp.Method()
                if (stmtMemberAccess.Expression is ElementAccessExpressionSyntax stmtElemAccess)
                {
                    var elemConverted = ConvertExpression(stmtElemAccess);
                    var tempName = _context.GenerateId("_elem");
                    _pendingStatements.Add(new BindStatementNode(
                        stmtSpan, tempName, null, false, elemConverted, new AttributeCollection()));
                    target = $"{tempName}.{stmtMethodName}";
                }
                // Hoist new-then-call: new Foo().Method() → temp = new Foo(); temp.Method()
                else if (stmtMemberAccess.Expression is ObjectCreationExpressionSyntax
                    || stmtMemberAccess.Expression is ImplicitObjectCreationExpressionSyntax)
                {
                    var newConverted = ConvertExpression(stmtMemberAccess.Expression);
                    var newTypeHint = ExtractTypeHint(stmtMemberAccess.Expression);
                    var tempName = _context.GenerateId("_new", newTypeHint);
                    _pendingStatements.Add(new BindStatementNode(
                        stmtSpan, tempName, null, false, newConverted, new AttributeCollection()));
                    target = $"{tempName}.{stmtMethodName}";
                }
                // Hoist chained call: foo.Bar().Baz() → temp = foo.Bar(); temp.Baz()
                else if (stmtMemberAccess.Expression is InvocationExpressionSyntax stmtInnerInvocation)
                {
                    var innerConverted = ConvertInvocationExpression(stmtInnerInvocation);
                    var innerMethodHint = ExtractInnerMethodName(stmtInnerInvocation);
                    var tempName = _context.GenerateId("_chain", innerMethodHint);
                    _pendingStatements.Add(new BindStatementNode(
                        stmtSpan, tempName, null, false, innerConverted, new AttributeCollection()));
                    target = $"{tempName}.{stmtMethodName}";
                }
                // Hoist member access chains containing indexers (e.g., boxes[0].Instance.Method())
                else if (stmtMemberAccess.Expression is MemberAccessExpressionSyntax && ContainsElementAccess(stmtMemberAccess.Expression))
                {
                    var chainConverted = ConvertExpression(stmtMemberAccess.Expression);
                    var tempName = _context.GenerateId("_idx");
                    _pendingStatements.Add(new BindStatementNode(
                        stmtSpan, tempName, null, false, chainConverted, new AttributeCollection()));
                    target = $"{tempName}.{stmtMethodName}";
                }
                // Hoist typeof-then-call and other complex targets
                else if (stmtMemberAccess.Expression is not IdentifierNameSyntax
                    && stmtMemberAccess.Expression is not MemberAccessExpressionSyntax
                    && stmtMemberAccess.Expression is not ThisExpressionSyntax
                    && stmtMemberAccess.Expression is not BaseExpressionSyntax
                    && stmtMemberAccess.Expression is not PredefinedTypeSyntax)
                {
                    var complexConverted = ConvertExpression(stmtMemberAccess.Expression);
                    var tempName = _context.GenerateId("_expr");
                    _pendingStatements.Add(new BindStatementNode(
                        stmtSpan, tempName, null, false, complexConverted, new AttributeCollection()));
                    target = $"{tempName}.{stmtMethodName}";
                }
            }

            var args = ConvertOrderedExpressions(invocation.ArgumentList.Arguments.Select(a => a.Expression),
                stageComplexArguments: true);

            // Hoist complex arguments (§NEW, §ARR, ternaries with §NEW) to temp bindings
            HoistComplexArguments(args, invocation.ArgumentList.Arguments);

            var hasNamedArgs = invocation.ArgumentList.Arguments.Any(a => a.NameColon != null);
            var stmtArgNames = hasNamedArgs
                ? invocation.ArgumentList.Arguments
                    .Select(a => a.NameColon?.Name.Identifier.ValueText)
                    .ToList()
                : null;

            var stmtArgModifiers = ExtractArgumentModifiers(invocation);

            // Check for Console.WriteLine as special case
            if (target == "Console.WriteLine" || target == "System.Console.WriteLine")
            {
                if (args.Count == 1)
                {
                    return new PrintStatementNode(GetTextSpan(node), args[0], isWriteLine: true);
                }
            }
            else if (target == "Console.Write" || target == "System.Console.Write")
            {
                if (args.Count == 1)
                {
                    return new PrintStatementNode(GetTextSpan(node), args[0], isWriteLine: false);
                }
            }

            // Safety net: if the target still contains characters that ParseValue() can't handle
            // (indexers, method calls with args, string literals, generic type args), the parser will fail.
            // Fall back to ConvertInvocationExpression which does more aggressive hoisting.
            if (target.Contains('[') || target.Contains('(') || target.Contains('"') || target.Contains('<'))
            {
                _pendingStatements.RemoveRange(invocationMark, _pendingStatements.Count - invocationMark);
                var exprResult = ConvertInvocationExpression(invocation);
                if (exprResult is CallExpressionNode callExpr)
                {
                    return new CallStatementNode(
                        GetTextSpan(node),
                        callExpr.Target,
                        fallible: false,
                        callExpr.Arguments.ToList(),
                        new AttributeCollection(),
                        stmtArgNames,
                        stmtArgModifiers,
                        typeArguments: callExpr.TypeArguments);
                }
                // If ConvertInvocationExpression returns a non-call (e.g., StringOp, native op),
                // wrap it in a discard bind: §B{_} expr
                return new BindStatementNode(
                    GetTextSpan(node), "_", null, false, exprResult, new AttributeCollection());
            }

            return new CallStatementNode(
                GetTextSpan(node),
                target,
                fallible: false,
                args,
                new AttributeCollection(),
                stmtArgNames,
                stmtArgModifiers);
        }

        // Handle ++ and -- (prefix or postfix) as compound assignment statements.
        // #1633/#1634: the operand is evaluated once, and a small integral type keeps its cast.
        if (expr is PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax
            && expr.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression
                or SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
        {
            _context.RecordFeatureUsage("compound-assignment");
            var operand = expr is PostfixUnaryExpressionSyntax post ? post.Operand : ((PrefixUnaryExpressionSyntax)expr).Operand;
            var increment = expr.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PreIncrementExpression;
            return ConvertAssignmentStatement(expr, operand,
                increment ? CompoundAssignmentOperator.Add : CompoundAssignmentOperator.Subtract,
                null, GetTextSpan(node));
        }

        if (expr is ConditionalAccessExpressionSyntax condAccess)
        {
            if (condAccess.WhenNotNull is not InvocationExpressionSyntax
                {
                    Expression: MemberBindingExpressionSyntax member
                } conditionalInvocation)
            {
                throw EscalateExpression(condAccess, "conditional-access-shape", preserveMember: true);
            }

            _context.RecordFeatureUsage("null-conditional");
            var span = GetTextSpan(node);
            var receiverName = _context.GenerateId("_nullcond");
            var receiver = ConvertExpression(condAccess.Expression);
            _pendingStatements.Add(new BindStatementNode(
                span, receiverName, null, false, receiver, new AttributeCollection()));

            var receiverType = _semanticModel?.GetTypeInfo(condAccess.Expression).Type;
            var nullableReceiver = receiverType is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            } nullableType ? nullableType : null;
            // `.Value` exists only on Nullable<T> of a resolved struct. With an unresolved type
            // argument Roslyn can read `EventHandler<Missing>?` as Nullable<…> although the
            // original is a nullable delegate, so `.Value.Invoke` would not compile (CS1061).
            // A resolved reference type argument is a nullable reference annotation (no `.Value`);
            // anything unresolved is preserved rather than guessed.
            var valueReceiver = nullableReceiver is { TypeArguments: [{ IsValueType: true, TypeKind: not TypeKind.Error }] };
            if (nullableReceiver != null && !valueReceiver
                && nullableReceiver is not { TypeArguments: [{ IsReferenceType: true, TypeKind: not TypeKind.Error }] })
                throw EscalateExpression(condAccess, "conditional-access-shape", preserveMember: true);
            var callReceiver = valueReceiver
                ? $"{receiverName}.Value"
                : receiverName;
            var arguments = conditionalInvocation.ArgumentList.Arguments;
            var convertedArguments = arguments.Select(argument =>
                ConvertConditionalRegion(argument.Expression, () =>
                    argument.Expression is LambdaExpressionSyntax or CollectionExpressionSyntax ||
                    argument.Expression is ObjectCreationExpressionSyntax { Initializer: not null } ||
                    argument.Expression is ImplicitObjectCreationExpressionSyntax { Initializer: not null }
                        ? PreserveConditionalOperand(argument.Expression)
                        : ConvertExpression(argument.Expression))).ToList();
            var names = arguments.Any(argument => argument.NameColon != null)
                ? arguments.Select(argument => argument.NameColon?.Name.Identifier.ValueText).ToList()
                : null;
            var typeArguments = member.Name is GenericNameSyntax generic
                ? generic.TypeArgumentList.Arguments.Select(type =>
                    TypeMapper.CSharpToCalor(type.ToString())).ToList()
                : null;
            var call = new CallStatementNode(span, $"{callReceiver}.{member.Name.Identifier.Text}",
                false, convertedArguments, new AttributeCollection(), names,
                ExtractArgumentModifiers(conditionalInvocation), typeArguments: typeArguments);
            // A type test is null identity, not an overloaded equality operator.
            var condition = new TypeOperationNode(span, TypeOp.Is,
                new ReferenceNode(span, receiverName), "object");
            return new IfStatementNode(span, _context.GenerateId("if"), condition,
                [call], Array.Empty<ElseIfClauseNode>(), null, new AttributeCollection());
        }

        // Default: wrap as call statement
        return new CallStatementNode(
            GetTextSpan(node),
            expr.ToString(),
            fallible: false,
            Array.Empty<ExpressionNode>(),
            new AttributeCollection());
    }

    /// <summary>
    /// Scans a syntax scope to find all variable names that are reassigned
    /// (via assignment expressions or increment/decrement operators).
    /// </summary>
    private static HashSet<string> CollectReassignedVariables(SyntaxNode scope)
    {
        var reassigned = new HashSet<string>();
        foreach (var assignment in scope.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            foreach (var name in AssignedLocalNames(assignment.Left))
                reassigned.Add(name);
        }
        foreach (var unary in scope.DescendantNodes().OfType<PostfixUnaryExpressionSyntax>())
        {
            // #1550 review: `(x)++` writes x too; AssignedLocalNames unwraps the parentheses.
            foreach (var name in AssignedLocalNames(unary.Operand))
                reassigned.Add(name);
        }
        foreach (var unary in scope.DescendantNodes().OfType<PrefixUnaryExpressionSyntax>())
        {
            if (unary.Operand is IdentifierNameSyntax id)
                reassigned.Add(id.Identifier.ValueText);
            else if (unary.IsKind(SyntaxKind.PreIncrementExpression) || unary.IsKind(SyntaxKind.PreDecrementExpression))
                foreach (var name in AssignedLocalNames(unary.Operand))
                    reassigned.Add(name);
        }
        foreach (var argument in scope.DescendantNodes().OfType<ArgumentSyntax>())
        {
            if (!argument.RefOrOutKeyword.IsKind(SyntaxKind.RefKeyword)
                && !argument.RefOrOutKeyword.IsKind(SyntaxKind.OutKeyword))
            {
                continue;
            }

            foreach (var name in AssignedLocalNames(argument.Expression))
                reassigned.Add(name);
        }
        foreach (var reference in scope.DescendantNodes().OfType<RefExpressionSyntax>())
        {
            foreach (var name in AssignedLocalNames(reference.Expression))
                reassigned.Add(name);
        }
        return reassigned;

        static IEnumerable<string> AssignedLocalNames(ExpressionSyntax target)
        {
            switch (target)
            {
                case IdentifierNameSyntax identifier:
                    yield return identifier.Identifier.ValueText;
                    break;
                case ParenthesizedExpressionSyntax parenthesized:
                    foreach (var name in AssignedLocalNames(parenthesized.Expression))
                        yield return name;
                    break;
                case TupleExpressionSyntax tuple:
                    foreach (var argument in tuple.Arguments)
                    {
                        foreach (var name in AssignedLocalNames(argument.Expression))
                            yield return name;
                    }
                    break;
                case RefExpressionSyntax reference:
                    foreach (var name in AssignedLocalNames(reference.Expression))
                        yield return name;
                    break;
            }
        }
    }

    /// <summary>
    /// Round-4 finding — can this type name appear inside a <c>§B{…}</c> header?
    /// <c>ParseAttributes</c> splits the header on <c>:</c>, so a name carrying
    /// a separator, a comma, a bracket or whitespace does not survive the round
    /// trip. The guard is on the RENDERED name rather than the symbol kind so a
    /// display form nobody anticipated still fails safe: the binding is emitted
    /// untyped, which is what it was before R4(a).
    /// </summary>
    private static bool IsSpellableInBindingHeader(string mapped)
    {
        foreach (var c in mapped)
        {
            if (c is ':' or ',' or '(' or ')' or '{' or '}' || char.IsWhiteSpace(c))
                return false;
        }

        return true;
    }

    private static readonly SymbolDisplayFormat NullableTypeDisplayFormat =
        SymbolDisplayFormat.MinimallyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.MinimallyQualifiedFormat.MiscellaneousOptions
            | SymbolDisplayMiscellaneousOptions
                .IncludeNullableReferenceTypeModifier);

    private string MapDeclarationType(
        TypeSyntax typeSyntax,
        ExpressionSyntax? initializer = null,
        SyntaxNode? declaration = null)
    {
        var mapped = TypeMapper.CSharpToCalor(typeSyntax.ToString());
        if (_semanticModel == null)
            return mapped;
        if (!ReferenceEquals(typeSyntax.SyntaxTree, _semanticModel.SyntaxTree))
            return mapped;

        ITypeSymbol? type;
        try
        {
            type = GetDeclaredType(declaration ?? typeSyntax.Parent)
                ?? _semanticModel.GetTypeInfo(
                    typeSyntax,
                    _cancellationToken).Type;
        }
        catch (ArgumentException)
        {
            return mapped;
        }
        if (type == null || type.TypeKind == TypeKind.Error)
        {
            RecordUnresolvedNullableSemantics(typeSyntax);
            return mapped;
        }

        // The serialized module header, not a transient '?' substitution,
        // carries the source's annotation-disabled declaration context.
        if (PreserveObliviousDeclarations)
            return typeSyntax.IsVar
                ? TypeMapper.CSharpToCalor(type.ToDisplayString(NullableTypeDisplayFormat))
                : mapped;

        var returnFlowAnnotation = GetReturnFlowAnnotation(typeSyntax.Parent);
        var nullableAnnotation = returnFlowAnnotation ?? type.NullableAnnotation;
        if (typeSyntax.IsVar)
        {
            if (initializer != null
                && _semanticModel.GetTypeInfo(
                    initializer,
                    _cancellationToken).Type is { TypeKind: not TypeKind.Error }
                    expressionType
                && HasAuthoritativeInferredType(expressionType, typeSyntax.SpanStart))
            {
                type = expressionType;
                nullableAnnotation = expressionType.NullableAnnotation;
            }
            if (!HasAuthoritativeInferredType(type, typeSyntax.SpanStart))
            {
                RecordUnresolvedNullableSemantics(typeSyntax);
                return mapped;
            }
            if (initializer is InvocationExpressionSyntax invocation
                && _semanticModel.GetSymbolInfo(
                    invocation,
                    _cancellationToken).Symbol is IMethodSymbol invokedMethod
                && nullableAnnotation
                    != Microsoft.CodeAnalysis.NullableAnnotation.Annotated
                && invokedMethod.ReturnType.NullableAnnotation
                    == Microsoft.CodeAnalysis.NullableAnnotation.None)
            {
                nullableAnnotation = Microsoft.CodeAnalysis.NullableAnnotation.None;
            }
            mapped = TypeMapper.CSharpToCalor(
                type.ToDisplayString(NullableTypeDisplayFormat));
        }

        if (returnFlowAnnotation == Microsoft.CodeAnalysis.NullableAnnotation.NotAnnotated
            && Parsing.AttributeHelper.TryUnwrapNullableAnnotation(mapped, out var nonNullReferent))
        {
            mapped = nonNullReferent;
        }

        if (type.SpecialType == SpecialType.System_String
            && initializer is LiteralExpressionSyntax literal
            && literal.IsKind(SyntaxKind.NullLiteralExpression))
        {
            mapped = TypeMapper.AnnotateNullableReference(mapped);
        }
        else if (type.IsReferenceType
            && nullableAnnotation
                == Microsoft.CodeAnalysis.NullableAnnotation.Annotated)
        {
            mapped = TypeMapper.AnnotateNullableReference(mapped);
        }
        else if (type.IsReferenceType
            && nullableAnnotation == Microsoft.CodeAnalysis.NullableAnnotation.None
            && (typeSyntax.IsVar
                ? HasKnownNullableContext(typeSyntax)
                : HasKnownDisabledAnnotationContext(typeSyntax))
            && !HasUnsupportedNestedObliviousShape(type)
            && !IsStableKnownNonNullInitializer(initializer, declaration))
        {
            mapped = TypeMapper.AnnotateNullableReference(mapped);
        }
        else if (type.IsReferenceType
            && nullableAnnotation == Microsoft.CodeAnalysis.NullableAnnotation.None
            && HasUnsupportedNestedObliviousShape(type))
        {
            RecordUnsupportedNestedObliviousShape(typeSyntax);
        }

        return mapped;
    }

    // Error recovery can leave a callee's unsubstituted type parameter inside a non-error array or generic type.
    private bool HasAuthoritativeInferredType(ITypeSymbol type, int position) => type switch
    {
        { TypeKind: TypeKind.Error } => false,
        ITypeParameterSymbol parameter => _semanticModel!
            .LookupNamespacesAndTypes(position, name: parameter.Name)
            .Any(symbol => SymbolEqualityComparer.Default.Equals(symbol, parameter)),
        IArrayTypeSymbol array => HasAuthoritativeInferredType(array.ElementType, position),
        INamedTypeSymbol named => named.TypeArguments.All(argument => HasAuthoritativeInferredType(argument, position))
            && (named.ContainingType is null || HasAuthoritativeInferredType(named.ContainingType, position)),
        IPointerTypeSymbol pointer => HasAuthoritativeInferredType(pointer.PointedAtType, position),
        IFunctionPointerTypeSymbol pointer => HasAuthoritativeInferredType(pointer.Signature.ReturnType, position)
            && pointer.Signature.Parameters.All(parameter => HasAuthoritativeInferredType(parameter.Type, position)),
        _ => true
    };

    private Microsoft.CodeAnalysis.NullableAnnotation? GetReturnFlowAnnotation(SyntaxNode? declaration)
    {
        IMethodSymbol? method = declaration switch
        {
            MethodDeclarationSyntax syntax => _semanticModel!.GetDeclaredSymbol(
                syntax, _cancellationToken),
            OperatorDeclarationSyntax syntax => _semanticModel!.GetDeclaredSymbol(
                syntax, _cancellationToken),
            ConversionOperatorDeclarationSyntax syntax => _semanticModel!.GetDeclaredSymbol(
                syntax, _cancellationToken),
            _ => null
        };
        if (method is null)
            return null;

        var attributes = method.GetReturnTypeAttributes();
        var compilation = _semanticModel!.Compilation;
        var notNullAttribute = compilation.GetTypeByMetadataName(
            "System.Diagnostics.CodeAnalysis.NotNullAttribute");
        var maybeNullAttribute = compilation.GetTypeByMetadataName(
            "System.Diagnostics.CodeAnalysis.MaybeNullAttribute");
        if (attributes.Any(attribute =>
                SymbolEqualityComparer.Default.Equals(
                    attribute.AttributeClass,
                    notNullAttribute)))
        {
            return Microsoft.CodeAnalysis.NullableAnnotation.NotAnnotated;
        }
        if (attributes.Any(attribute =>
                SymbolEqualityComparer.Default.Equals(
                    attribute.AttributeClass,
                    maybeNullAttribute)))
        {
            return Microsoft.CodeAnalysis.NullableAnnotation.Annotated;
        }
        return null;
    }

    private void RecordUnresolvedNullableSemantics(TypeSyntax typeSyntax)
    {
        if (!HasKnownNullableContext(typeSyntax)
            || !_nullableResolutionWarningStarts.Add(typeSyntax.SpanStart))
        {
            return;
        }

        var position = typeSyntax.GetLocation()
            .GetLineSpan().StartLinePosition;
        _context.AddWarning(
            $"Nullable semantics for '{typeSyntax}' could not be resolved; preserving syntax-only type mapping.",
            feature: "nullable-semantic-unresolved",
            line: position.Line + 1,
            column: position.Character + 1);
    }

    private void RecordUnsupportedNestedObliviousShape(TypeSyntax typeSyntax)
    {
        if (!_nullableResolutionWarningStarts.Add(typeSyntax.SpanStart))
            return;

        var position = typeSyntax.GetLocation()
            .GetLineSpan().StartLinePosition;
        _context.AddWarning(
            $"Nested oblivious reference semantics for '{typeSyntax}' are not modeled; preserving syntax-only type mapping.",
            feature: "nullable-oblivious-nested-shape",
            line: position.Line + 1,
            column: position.Character + 1);
    }

    private static bool HasUnsupportedNestedObliviousShape(ITypeSymbol type)
        => type is IArrayTypeSymbol
            || type is INamedTypeSymbol { TypeArguments.Length: > 0 };

    private bool IsStableKnownNonNullInitializer(
        ExpressionSyntax? initializer,
        SyntaxNode? declaration)
        => IsKnownNonNullExpression(initializer)
            && (declaration is not VariableDeclaratorSyntax variable
                || !_reassignedVariables.Contains(variable.Identifier.ValueText));

    private ITypeSymbol? GetDeclaredType(SyntaxNode? declaration)
        => declaration switch
        {
            VariableDeclaratorSyntax variable =>
                _semanticModel!.GetDeclaredSymbol(
                    variable,
                    _cancellationToken) switch
                {
                    ILocalSymbol local => local.Type,
                    IFieldSymbol field => field.Type,
                    IEventSymbol @event => @event.Type,
                    _ => null
                },
            ParameterSyntax parameter =>
                (_semanticModel!.GetDeclaredSymbol(
                    parameter,
                    _cancellationToken) as IParameterSymbol)?.Type,
            MethodDeclarationSyntax method =>
                _semanticModel!.GetDeclaredSymbol(
                    method,
                    _cancellationToken)?.ReturnType,
            OperatorDeclarationSyntax @operator =>
                _semanticModel!.GetDeclaredSymbol(
                    @operator,
                    _cancellationToken)?.ReturnType,
            ConversionOperatorDeclarationSyntax conversion =>
                _semanticModel!.GetDeclaredSymbol(
                    conversion,
                    _cancellationToken)?.ReturnType,
            DelegateDeclarationSyntax @delegate =>
                (_semanticModel!.GetDeclaredSymbol(
                    @delegate,
                    _cancellationToken) as INamedTypeSymbol)?
                    .DelegateInvokeMethod?.ReturnType,
            PropertyDeclarationSyntax property =>
                _semanticModel!.GetDeclaredSymbol(
                    property,
                    _cancellationToken)?.Type,
            IndexerDeclarationSyntax indexer =>
                _semanticModel!.GetDeclaredSymbol(
                    indexer,
                    _cancellationToken)?.Type,
            EventDeclarationSyntax @event =>
                _semanticModel!.GetDeclaredSymbol(
                    @event,
                    _cancellationToken)?.Type,
            _ => null
        };

    private bool HasKnownDisabledAnnotationContext(TypeSyntax typeSyntax)
    {
        if (_hasEvaluatedNullableContext)
            return true;

        var nullableContext = _semanticModel!.GetNullableContext(
            typeSyntax.SpanStart);
        return !nullableContext.HasFlag(
                NullableContext.AnnotationsEnabled)
            && !nullableContext.HasFlag(
                NullableContext.AnnotationsContextInherited);
    }

    private bool HasKnownNullableContext(TypeSyntax typeSyntax)
    {
        if (_hasEvaluatedNullableContext)
            return true;

        return !_semanticModel!.GetNullableContext(typeSyntax.SpanStart)
            .HasFlag(NullableContext.AnnotationsContextInherited);
    }

    private string MapAsyncReturnType(
        MethodDeclarationSyntax method,
        string unwrappedReturnType)
    {
        // Only an ordinary Task spelling can be losslessly abbreviated to its body result.
        // Preserve ValueTask, aliases and qualified carriers in the public CLR signature.
        if (method.ReturnType is not GenericNameSyntax { Identifier.ValueText: "Task" }
            and not IdentifierNameSyntax { Identifier.ValueText: "Task" })
            return MapDeclarationType(method.ReturnType);
        var mapped = TypeMapper.CSharpToCalor(unwrappedReturnType);
        if (PreserveObliviousDeclarations)
            return mapped;
        if (_semanticModel?.GetDeclaredSymbol(
                method,
                _cancellationToken) is not IMethodSymbol symbol
            || symbol.ReturnType is not INamedTypeSymbol named
            || named.TypeArguments.Length != 1
            || named.Name is not ("Task" or "ValueTask")
            || named.ContainingNamespace.ToDisplayString()
                != "System.Threading.Tasks")
        {
            return mapped;
        }

        var resultType = named.TypeArguments[0];
        if (resultType.NullableAnnotation
                == Microsoft.CodeAnalysis.NullableAnnotation.None
            && HasUnsupportedNestedObliviousShape(resultType))
        {
            RecordUnsupportedNestedObliviousShape(method.ReturnType);
            return mapped;
        }
        return resultType.IsReferenceType
            && resultType.NullableAnnotation
                == Microsoft.CodeAnalysis.NullableAnnotation.None
            && HasKnownDisabledAnnotationContext(method.ReturnType)
            ? TypeMapper.AnnotateNullableReference(mapped)
            : mapped;
    }

    private bool IsKnownNonNullExpression(
        ExpressionSyntax? expression)
    {
        if (expression == null)
            return false;

        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;

        return expression is ObjectCreationExpressionSyntax
            or ImplicitObjectCreationExpressionSyntax
            or ArrayCreationExpressionSyntax
            or ImplicitArrayCreationExpressionSyntax
            or StackAllocArrayCreationExpressionSyntax
            or CollectionExpressionSyntax
            or AnonymousObjectCreationExpressionSyntax
            or InterpolatedStringExpressionSyntax
            or ThisExpressionSyntax
            or BaseExpressionSyntax
            or TypeOfExpressionSyntax
            or LambdaExpressionSyntax
            or AnonymousMethodExpressionSyntax
            || expression is LiteralExpressionSyntax literal
                && !literal.IsKind(SyntaxKind.NullLiteralExpression)
                && !literal.IsKind(SyntaxKind.DefaultLiteralExpression);
    }

    private BindStatementNode ConvertLocalDeclaration(LocalDeclarationStatementSyntax node)
    {
        _context.IncrementConverted();

        var variable = node.Declaration.Variables.First();
        var name = variable.Identifier.ValueText;
        var typeName = node.Declaration.Type.IsVar
            ? null
            : MapDeclarationType(
                node.Declaration.Type,
                variable.Initializer?.Value,
                variable);
        var isMutable = _reassignedVariables.Contains(name);

        // v0.17 R4(a) / #1128 — a `var` bound to a CALL loses its type, and with
        // it every member access on the result. `var evens = numbers.Where(…)`
        // emitted `§B{evens}` untyped, so `evens.OrderBy` had no receiver type to
        // resolve against and became Calor0411 `unknown`; the converter had
        // meanwhile written a narrow `§E{alloc}` on the method, and the two
        // disagreed as Calor0410.
        //
        // The manifest was never the gap: `System.Linq.Enumerable` is already
        // covered with `extensionProvider: true` and every operator. What broke
        // was the TYPE CHAIN — the first call's result is untyped, so the second
        // call cannot be resolved even though its entry exists. Roslyn knows the
        // type here; writing it down restores resolution instead of guessing at
        // it, which is why this is preferred over #1128's other option of
        // widening the row the converter asserts.
        //
        // Narrow on purpose: only a `var` whose initializer is an INVOCATION, so
        // ordinary `var x = 1` and `var x = new T()` keep their existing output.
        if (typeName == null
            && _semanticModel != null
            && variable.Initializer?.Value is InvocationExpressionSyntax)
        {
            var declared = _semanticModel.GetTypeInfo(node.Declaration.Type).Type;

            // Round-4 finding — a type is only usable here if it has a NAME the
            // §B header can carry. An anonymous type renders as
            // `<anonymous type: string Name, int Len>` and a tuple as
            // `(bool ok, int count)`; both contain `:`, `,` and spaces, which is
            // exactly what ParseAttributes splits the header on, so writing
            // either produced source that no longer compiles. On main these were
            // untyped `§B{q}` and stayed correct — an untyped binding is the
            // right answer whenever the type cannot be spelled.
            if (declared != null
                && declared.TypeKind != Microsoft.CodeAnalysis.TypeKind.Error
                && declared.SpecialType != Microsoft.CodeAnalysis.SpecialType.System_Void
                && !declared.IsAnonymousType
                && !declared.IsTupleType)
            {
                var mapped = MapDeclarationType(
                    node.Declaration.Type,
                    variable.Initializer.Value,
                    variable);
                if (!string.IsNullOrWhiteSpace(mapped)
                    && mapped != "var"
                    && IsSpellableInBindingHeader(mapped))
                {
                    typeName = mapped;
                }
            }
            else
            {
                RecordUnresolvedNullableSemantics(node.Declaration.Type);
            }
        }
        else if (typeName == null
            && _semanticModel != null
            && variable.Initializer?.Value is { } initializerValue
            && ContainsPreservedDictionaryInitializer(initializerValue)
            && _semanticModel.GetDeclaredSymbol(variable) is ILocalSymbol local
            && TryMapPreservedDictionaryLocalType(local.Type) is { } inferredDictionaryType)
        {
            typeName = inferredDictionaryType;
        }

        // Track variable-to-type mapping for effect inference on instance calls
        if (_semanticModel != null)
        {
            var typeInfo = _semanticModel.GetTypeInfo(node.Declaration.Type);
            if (typeInfo.Type != null
                && (!node.Declaration.Type.IsVar
                    || HasAuthoritativeInferredType(typeInfo.Type, node.Declaration.Type.SpanStart)))
            {
                var fullTypeName = typeInfo.Type.ToDisplayString(Microsoft.CodeAnalysis.SymbolDisplayFormat.FullyQualifiedFormat)
                    .Replace("global::", "");
                _variableTypeMap[name] = fullTypeName;
            }
        }

        if (!_variableTypeMap.ContainsKey(name))
        {
            if (!node.Declaration.Type.IsVar)
            {
                // Explicit type: use the syntax text
                var rawType = node.Declaration.Type.ToString();
                _variableTypeMap[name] = Calor.Compiler.Effects.EffectEnforcementPass.MapShortTypeNameToFullName(rawType);
            }
            else if (variable.Initializer?.Value is ObjectCreationExpressionSyntax objCreate)
            {
                // var x = new TypeName(...) — infer type from constructor
                var createdType = objCreate.Type.ToString();
                _variableTypeMap[name] = Calor.Compiler.Effects.EffectEnforcementPass.MapShortTypeNameToFullName(createdType);
            }
            else if (variable.Initializer?.Value is ImplicitObjectCreationExpressionSyntax)
            {
                // var x = new() — can't infer without semantic model
            }
        }
        // Emit `default` for uninitialized declarations to prevent the parser from
        // consuming the next statement as the binding's value expression (Calor0104).
        var initializer = variable.Initializer != null
            ? ConvertExpression(variable.Initializer.Value)
            : DefaultValue(node, GetTextSpan(node));

        return new BindStatementNode(
            GetTextSpan(node),
            name,
            typeName,
            isMutable,
            initializer,
            new AttributeCollection());
    }

    private IReadOnlyList<BindStatementNode> ConvertLocalDeclarationMultiple(LocalDeclarationStatementSyntax node)
    {
        var results = new List<BindStatementNode>();
        foreach (var variable in node.Declaration.Variables)
        {
            _context.IncrementConverted();
            var name = variable.Identifier.ValueText;
            var isMutable = _reassignedVariables.Contains(name);
            var typeName = node.Declaration.Type.IsVar
                ? null
                : MapDeclarationType(
                    node.Declaration.Type,
                    variable.Initializer?.Value,
                    variable);
            var initializer = variable.Initializer != null
                ? ConvertExpression(variable.Initializer.Value)
                : DefaultValue(node, GetTextSpan(node));

            results.Add(new BindStatementNode(
                GetTextSpan(node),
                name,
                typeName,
                isMutable,
                initializer,
                new AttributeCollection()));
        }

        return results;
    }

    /// <summary>
    /// Checks if an expression is a chained method invocation (e.g., a.Where(...).First()).
    /// </summary>
    private bool IsChainedInvocation(ExpressionSyntax expression)
    {
        return expression is InvocationExpressionSyntax invocation
            && !HasComputedCallTarget(invocation)
            && invocation.Expression is MemberAccessExpressionSyntax memberAccess
            && (memberAccess.Expression is InvocationExpressionSyntax
                || memberAccess.Expression is ElementAccessExpressionSyntax);
    }

    /// <summary>
    /// Checks if a chained invocation would be handled by native operations (string, StringBuilder,
    /// regex, char) in ConvertInvocationExpression. If so, decomposition should be skipped to
    /// preserve the native operation output.
    ///
    /// COUPLING NOTE: This heuristic mirrors the native-op detection in ConvertInvocationExpression
    /// (lines ~2489-2568). The two must stay aligned:
    ///   - StringBuilder detection here (line ~1456) ↔ TryGetStringBuilderOperation calls (lines ~2491-2514)
    ///   - String method list here (line ~1462) ↔ TryGetStringOperation (line ~2501)
    ///   - Static string/Regex/Char patterns here ↔ static checks (lines ~2532-2568)
    /// If a new native op category is added to ConvertInvocationExpression, add a corresponding
    /// check here, or those chains will be incorrectly decomposed instead of using native ops.
    /// See also: CSharpToCalorConversionTests.StringBuilderChainPreservesNativeOps_* tests.
    /// </summary>
    private bool WouldChainUseNativeOps(InvocationExpressionSyntax invocation)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
            return false;

        var methodName = memberAccess.Name.Identifier.Text;
        var targetStr = memberAccess.Expression.ToString();

        if (IsStringBuilderReceiver(memberAccess.Expression))
        {
            return methodName is "Append" or "AppendLine" or "Insert" or "Remove" or "Clear" or "ToString";
        }

        // String methods
        if (CanUseNativeStringOperation(invocation)
            && methodName is "Contains" or "StartsWith" or "EndsWith" or "IndexOf" or "Replace"
            or "Trim" or "TrimStart" or "TrimEnd" or "ToUpper" or "ToLower" or "Substring"
            or "Split" or "Join" or "PadLeft" or "PadRight" or "ToString" or "ToCharArray"
            or "Insert" or "Remove" or "Length" or "IsNullOrEmpty" or "IsNullOrWhiteSpace")
        {
            return true;
        }

        // Static string methods
        if (targetStr.StartsWith("string.") || targetStr.StartsWith("String."))
            return IsMetadataMember(invocation, "System.String");

        // Regex methods
        if (targetStr.StartsWith("Regex.") || targetStr.Contains("RegularExpressions.Regex."))
            return true;

        // Char methods
        if (targetStr.StartsWith("char.") || targetStr.StartsWith("Char."))
            return true;

        return false;
    }

    private bool IsStringBuilderReceiver(ExpressionSyntax receiver)
        => _semanticModel?.GetTypeInfo(receiver).Type is INamedTypeSymbol type
            && type.DeclaringSyntaxReferences.Length == 0
            && SymbolEqualityComparer.Default.Equals(type,
                _semanticModel.Compilation.GetTypeByMetadataName("System.Text.StringBuilder"));

    private bool CanUseNativeStringOperation(InvocationExpressionSyntax invocation)
    {
        if (_semanticModel is not { } model
            || invocation.SyntaxTree != model.SyntaxTree
            || invocation.Expression is not MemberAccessExpressionSyntax member
            || model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol { IsStatic: false } method
            || model.GetTypeInfo(member.Expression).Type is not { } receiverType)
            return false;
        if (IsMetadataMember(invocation, "System.String")
            && receiverType.SpecialType == SpecialType.System_String)
            return true;

        // CLR scalars cannot override ToString with user code; retain their existing str lowering.
        return method is { Name: "ToString", Parameters.Length: 0, DeclaringSyntaxReferences.Length: 0 }
            && receiverType.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char
                or SpecialType.System_SByte or SpecialType.System_Byte
                or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32
                or SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal
                or SpecialType.System_IntPtr or SpecialType.System_UIntPtr
            && SymbolEqualityComparer.Default.Equals(method.ContainingType,
                model.Compilation.GetSpecialType(receiverType.SpecialType));
    }

    /// <summary>
    /// Collects all steps in a method chain from innermost to outermost.
    /// For a.Where(...).Select(...).First(), returns:
    ///   [("a", "Where", args1), (null, "Select", args2), (null, "First", args3)]
    /// where null target means "use previous step's result".
    /// </summary>
    private List<(string? baseTarget, string methodName, List<ExpressionNode> args, TextSpan span, List<StatementNode> hoists)> CollectChainSteps(
        InvocationExpressionSyntax invocation)
    {
        var steps = new List<(string? baseTarget, string methodName, List<ExpressionNode> args, TextSpan span, List<StatementNode> hoists)>();
        var current = invocation;
        // #943 (D1 RO-SYN-3, RO-COPY-4): chain steps keep no argument modifiers; preserve.
        if (invocation.DescendantNodesAndSelf(node => node is not AnonymousFunctionExpressionSyntax)
                .OfType<ArgumentSyntax>().FirstOrDefault(a => !a.RefKindKeyword.IsKind(SyntaxKind.None)) is { } byReference)
            throw EscalateExpression(byReference, "ref-parameter");
        if (invocation.DescendantNodesAndSelf(node => node is not AnonymousFunctionExpressionSyntax)
                .OfType<ArgumentSyntax>().FirstOrDefault(a => a.NameColon != null) is { } namedArgument)
            throw EscalateExpression(namedArgument, "named-argument");

        while (current.Expression is MemberAccessExpressionSyntax memberAccess)
        {
            var methodName = memberAccess.Name.Identifier.Text;
            var span = GetTextSpan(current);
            // #1677 (Codex round 1): each step's hoists are kept with the step and emitted right
            // before its call, in C#'s order: the base receiver, then the step's arguments. They
            // used to be emitted together ahead of the first call, outermost step first, so a
            // later step's argument (`c.Next().Use(F().Val())`) ran before an earlier call.
            var stepMark = _pendingStatements.Count;
            var isBase = memberAccess.Expression is not InvocationExpressionSyntax;
            string? baseTarget = null;
            if (isBase)
            {
                // Base of the chain — has a concrete target
                // If the base is an object creation (new Foo()), hoist to a temp bind
                // so the chain decomposition produces §NEW + bind instead of raw text
                if (memberAccess.Expression is ObjectCreationExpressionSyntax
                    || memberAccess.Expression is ImplicitObjectCreationExpressionSyntax)
                {
                    var newConverted = ConvertExpression(memberAccess.Expression);
                    var newTypeHint = ExtractTypeHint(memberAccess.Expression);
                    baseTarget = _context.GenerateId("_new", newTypeHint);
                    _pendingStatements.Add(new BindStatementNode(
                        span, baseTarget, null, false, newConverted, new AttributeCollection()));
                }
                else
                {
                    baseTarget = memberAccess.Expression.ToString();
                }
            }

            var args = ConvertOrderedExpressions(current.ArgumentList.Arguments.Select(a => a.Expression),
                stageComplexArguments: true);

            // Hoist complex arguments. An expression-bodied lambda stays in place: 0.30 writes
            // it inline (`xs.Where(x => x > 0)`), and an untyped `let _lam = x => …` temp has no
            // natural delegate type in C# (CS8917). Only a block body needs a binding of its own.
            for (int i = 0; i < args.Count; i++)
            {
                if (IsBlockLambda(args[i]))
                {
                    RequireNaturallyTypedBlockLambda(args[i]);
                    var tempName = _context.GenerateId("_lam", methodName);
                    _pendingStatements.Add(new BindStatementNode(
                        span, tempName, null, false, args[i], new AttributeCollection()));
                    args[i] = new ReferenceNode(args[i].Span, tempName);
                }
                else if (args[i] is NewExpressionNode newNode)
                {
                    var tempName = _context.GenerateId("_new", newNode.TypeName);
                    _pendingStatements.Add(new BindStatementNode(
                        span, tempName, null, false, args[i], new AttributeCollection()));
                    args[i] = new ReferenceNode(args[i].Span, tempName);
                }
                else if (args[i] is ConditionalExpressionNode condNode
                    && ContainsComplexNode(condNode))
                {
                    var tempName = _context.GenerateId("_tern");
                    _pendingStatements.Add(new BindStatementNode(
                        span, tempName, null, false, args[i], new AttributeCollection()));
                    args[i] = new ReferenceNode(args[i].Span, tempName);
                }
            }

            if (isBase && HoistsHaveEffects(stepMark))
                RequireFixedEarlierOperand(memberAccess.Expression, new ReferenceNode(span, baseTarget!),
                    current.ArgumentList.Arguments.Select(argument => argument.Expression).ToArray());

            var hoists = _pendingStatements.GetRange(stepMark, _pendingStatements.Count - stepMark);
            _pendingStatements.RemoveRange(stepMark, hoists.Count);
            steps.Add((baseTarget, methodName, args, span, hoists));
            if (isBase)
                break;
            current = (InvocationExpressionSyntax)memberAccess.Expression;
        }

        // Reverse so innermost (base) is first
        steps.Reverse();
        return steps;
    }

    /// <summary>
    /// Decomposes a chained invocation in a local declaration into multiple bind statements.
    /// var result = products.Where(...).First()
    /// becomes:
    ///   var _chain1 = products.Where(...)
    ///   var result = _chain1.First()
    /// </summary>
    private IReadOnlyList<StatementNode> DecomposeChainedLocalDeclaration(LocalDeclarationStatementSyntax node)
    {
        _context.RecordFeatureUsage("linq-method-chain");

        var variable = node.Declaration.Variables.First();
        var finalName = variable.Identifier.ValueText;
        var finalTypeName = node.Declaration.Type.IsVar
            ? null
            : MapDeclarationType(
                node.Declaration.Type,
                variable.Initializer?.Value,
                variable);
        var finalIsMutable = _reassignedVariables.Contains(finalName);

        var chainInvocation = (InvocationExpressionSyntax)variable.Initializer!.Value;
        var steps = CollectChainSteps(chainInvocation);

        return EmitChainSteps(steps, finalName, finalTypeName, finalIsMutable, GetTextSpan(node));
    }

    /// <summary>
    /// Decomposes a chained invocation in an expression statement into bind + call statements.
    /// products.Where(...).ToList()
    /// becomes:
    ///   var _chain1 = products.Where(...)
    ///   _chain1.ToList()
    /// </summary>
    private IReadOnlyList<StatementNode> DecomposeChainedExpressionStatement(ExpressionStatementSyntax node)
    {
        _context.RecordFeatureUsage("linq-method-chain");
        _context.IncrementConverted();

        var chainInvocation = (InvocationExpressionSyntax)node.Expression;
        var steps = CollectChainSteps(chainInvocation);

        if (steps.Count < 2)
        {
            // Not actually chained, convert normally
            return new[] { ConvertExpressionStatement(node) };
        }

        var results = new List<StatementNode>();
        var span = GetTextSpan(node);
        string? prevTempName = null;

        // Emit all steps except the last as bind statements
        for (int i = 0; i < steps.Count - 1; i++)
        {
            var step = steps[i];
            var target = i == 0 ? step.baseTarget! : prevTempName!;
            var tempName = _context.GenerateId("_chain", step.methodName);

            results.AddRange(step.hoists);
            var callExpr = new CallExpressionNode(step.span, $"{target}.{step.methodName}", step.args);
            results.Add(new BindStatementNode(span, tempName, null, false, callExpr, new AttributeCollection()));
            prevTempName = tempName;
        }

        // Last step becomes a call statement (no assignment, expression statement)
        var lastStep = steps[^1];
        var lastTarget = prevTempName!;
        results.AddRange(lastStep.hoists);
        results.Add(new CallStatementNode(
            span,
            $"{lastTarget}.{lastStep.methodName}",
            false,
            lastStep.args,
            new AttributeCollection()));

        return results;
    }

    /// <summary>
    /// Decomposes a chained invocation in a return statement into bind statements + final return.
    /// return products.Where(...).First()
    /// becomes:
    ///   var _chain1 = products.Where(...)
    ///   return _chain1.First()
    /// </summary>
    private IReadOnlyList<StatementNode> DecomposeChainedReturnStatement(ReturnStatementSyntax node)
    {
        _context.RecordFeatureUsage("linq-method-chain");
        _context.IncrementConverted();

        var chainInvocation = (InvocationExpressionSyntax)node.Expression!;
        var steps = CollectChainSteps(chainInvocation);

        if (steps.Count < 2)
        {
            // Not actually chained, convert normally
            return new[] { ConvertReturnStatement(node) };
        }

        var results = new List<StatementNode>();
        var span = GetTextSpan(node);
        string? prevTempName = null;

        // Emit all steps except the last as bind statements
        for (int i = 0; i < steps.Count - 1; i++)
        {
            var step = steps[i];
            var target = i == 0 ? step.baseTarget! : prevTempName!;
            var tempName = _context.GenerateId("_chain", step.methodName);

            results.AddRange(step.hoists);
            var callExpr = new CallExpressionNode(step.span, $"{target}.{step.methodName}", step.args);
            results.Add(new BindStatementNode(span, tempName, null, false, callExpr, new AttributeCollection()));
            prevTempName = tempName;
        }

        // Last step becomes the return value
        var lastStep = steps[^1];
        var lastTarget = prevTempName!;
        results.AddRange(lastStep.hoists);
        var lastCallExpr = new CallExpressionNode(lastStep.span, $"{lastTarget}.{lastStep.methodName}", lastStep.args);
        results.Add(new ReturnStatementNode(span, lastCallExpr));

        return results;
    }

    /// <summary>
    /// Emits bind statements for chain steps, with the final step using the provided name and type.
    /// </summary>
    private IReadOnlyList<StatementNode> EmitChainSteps(
        List<(string? baseTarget, string methodName, List<ExpressionNode> args, TextSpan span, List<StatementNode> hoists)> steps,
        string finalName,
        string? finalTypeName,
        bool finalIsMutable,
        TextSpan statementSpan)
    {
        if (steps.Count < 2)
        {
            // Not actually chained — fall back to single bind
            var step = steps[0];
            var callExpr = new CallExpressionNode(step.span, $"{step.baseTarget}.{step.methodName}", step.args);
            return new List<StatementNode>(step.hoists)
            {
                new BindStatementNode(statementSpan, finalName, finalTypeName, finalIsMutable, callExpr, new AttributeCollection())
            };
        }

        var results = new List<StatementNode>();
        string? prevTempName = null;

        for (int i = 0; i < steps.Count; i++)
        {
            _context.IncrementConverted();
            var step = steps[i];
            var target = i == 0 ? step.baseTarget! : prevTempName!;
            var isLast = i == steps.Count - 1;

            results.AddRange(step.hoists);
            // Hoist complex arguments (§NEW, ternaries with §NEW) from chain step args
            HoistComplexArguments(step.args);
            if (_pendingStatements.Count > 0)
            {
                results.AddRange(_pendingStatements);
                _pendingStatements.Clear();
            }

            var callExpr = new CallExpressionNode(step.span, $"{target}.{step.methodName}", step.args);

            if (isLast)
            {
                // Final step uses the original variable name and type
                results.Add(new BindStatementNode(
                    statementSpan, finalName, finalTypeName, finalIsMutable, callExpr, new AttributeCollection()));
            }
            else
            {
                // Intermediate step uses a generated temp name with no type
                var tempName = _context.GenerateId("_chain", step.methodName);
                results.Add(new BindStatementNode(
                    statementSpan, tempName, null, false, callExpr, new AttributeCollection()));
                prevTempName = tempName;
            }
        }

        return results;
    }

    private IfStatementNode ConvertIfStatement(IfStatementSyntax node)
    {
        _context.RecordFeatureUsage("if");
        _context.IncrementConverted();

        var id = _context.GenerateId("if");
        var conditionMark = _pendingStatements.Count;
        var condition = ConvertExpression(node.Condition);

        var introducesLocals = node.Condition.DescendantNodesAndSelf()
            .Any(syntax => syntax is DeclarationExpressionSyntax or IsPatternExpressionSyntax);
        // #1633 audit: staging a call ahead of the condition moves it before the operands C#
        // evaluates first; that is allowed only when none of them can observe the call.
        var stagingKeepsOrder = CallStagingKeepsOrder(node.Condition);
        // #1677 (Codex round 1): converting the condition can itself hoist a call ahead of the
        // `if` (`_chainF = F()` for `F().N()`), which moves it the same way staging would.
        if (!stagingKeepsOrder && !introducesLocals && HoistsHaveEffects(conditionMark))
            throw EscalateExpression(node.Condition, "compound-assignment-order");
        condition = HoistCallsFromCondition(condition, !introducesLocals && stagingKeepsOrder);

        var (chainBindings, patternBindings) = SplitConditionHoists(_pendingStatements);
        _pendingStatements.Clear();

        var result = BuildIfStatement(node, id, condition, patternBindings);

        // Restore chain bindings to _pendingStatements AFTER all body conversions
        // (body ConvertBlock calls clear _pendingStatements, so we must restore last)
        // ConvertBlock's FlushPendingStatements will emit these before the if statement
        _pendingStatements.AddRange(chainBindings);
        return result;
    }

    /// <summary>
    /// Separates what converting a condition hoisted: pattern variable bindings (from `is`
    /// patterns) go at the start of the body the condition guards; everything else (temps the
    /// condition reads, and the update of a hoisted <c>x++</c>, #1633 audit) runs before the test.
    /// </summary>
    private static (List<StatementNode> Before, List<StatementNode> Pattern) SplitConditionHoists(
        IEnumerable<StatementNode> hoisted)
    {
        var before = new List<StatementNode>();
        var pattern = new List<StatementNode>();
        foreach (var stmt in hoisted)
        {
            if (stmt is BindStatementNode bind && !(bind.Name.StartsWith("_chain") || bind.Name.StartsWith("_cast") || bind.Name.StartsWith("_pre")
                || bind.Name.StartsWith("_idx") || bind.Name.StartsWith("_elem") || bind.Name.StartsWith("_new")
                || bind.Name.StartsWith("_typeof") || bind.Name.StartsWith("_expr") || bind.Name.StartsWith("_asg")))
                pattern.Add(stmt);
            else
                before.Add(stmt);
        }
        return (before, pattern);
    }

    private IfStatementNode BuildIfStatement(IfStatementSyntax node, string id, ExpressionNode condition,
        List<StatementNode> patternBindings)
    {
        var thenBody = ConvertEmbeddedStatement(node.Statement);

        // Inject pattern variable bindings at the start of the then-body
        if (patternBindings.Count > 0)
        {
            var combined = new List<StatementNode>(patternBindings);
            combined.AddRange(thenBody);
            thenBody = combined;
        }

        var elseIfClauses = new List<ElseIfClauseNode>();
        IReadOnlyList<StatementNode>? elseBody = null;

        var currentElse = node.Else;
        while (currentElse != null)
        {
            if (currentElse.Statement is IfStatementSyntax elseIfStmt)
            {
                // #1632 audit: an else-if condition runs only when the earlier ones are false, so
                // what converting it hoists must not run ahead of the whole chain.
                var enclosing = _pendingStatements.ToList();
                _pendingStatements.Clear();
                ExpressionNode elseIfCondition;
                List<StatementNode> hoisted;
                try
                {
                    elseIfCondition = ConvertExpression(elseIfStmt.Condition);
                    hoisted = _pendingStatements.ToList();
                }
                finally
                {
                    _pendingStatements.Clear();
                    _pendingStatements.AddRange(enclosing);
                }

                if (hoisted.Count > 0)
                {
                    // else { hoisted; if (condition) ... else ... }
                    var (before, pattern) = SplitConditionHoists(hoisted);
                    before.Add(BuildIfStatement(elseIfStmt, _context.GenerateId("if"), elseIfCondition, pattern));
                    elseBody = before;
                    break;
                }

                var elseIfBody = ConvertEmbeddedStatement(elseIfStmt.Statement);

                elseIfClauses.Add(new ElseIfClauseNode(
                    GetTextSpan(elseIfStmt),
                    elseIfCondition,
                    elseIfBody));

                currentElse = elseIfStmt.Else;
            }
            else
            {
                elseBody = ConvertEmbeddedStatement(currentElse.Statement);
                currentElse = null;
            }
        }

        return new IfStatementNode(
            GetTextSpan(node),
            id,
            condition,
            thenBody,
            elseIfClauses,
            elseBody,
            new AttributeCollection());
    }

    /// <summary>
    /// #1633 audit: HoistCallsFromCondition binds parts of a condition to temps ahead of the
    /// <c>if</c>: a whole <c>&amp;&amp;</c>/<c>||</c> that contains a call, or a call, reached through
    /// other binary and unary operators. A staged part then runs before the operands to its left
    /// that stay inline. That keeps C#'s order only when each such operand is a constant,
    /// <c>this</c>, a type, a fixed local, or itself staged (staged parts keep their order).
    /// </summary>
    private bool CallStagingKeepsOrder(ExpressionSyntax condition)
    {
        if (_semanticModel == null || condition.SyntaxTree != _semanticModel.SyntaxTree)
            return true;
        var model = _semanticModel;
        static bool HasCall(SyntaxNode node) => node.DescendantNodesAndSelf(child => child is not AnonymousFunctionExpressionSyntax)
            .Any(child => child is InvocationExpressionSyntax);
        // Inline operands met so far, in evaluation order; false once one may change.
        var inlineFixed = true;
        var keepsOrder = true;
        void Walk(ExpressionSyntax expression)
        {
            var node = Unparen(expression);
            if (node is BinaryExpressionSyntax logical
                && logical.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression)
            {
                if (HasCall(logical))
                {
                    keepsOrder &= inlineFixed;
                    StagedConversion(expression, logical);
                }
                else
                    inlineFixed &= IsFixedOperand(logical);
                return;
            }
            if (node is InvocationExpressionSyntax)
            {
                keepsOrder &= inlineFixed;
                StagedConversion(expression, node);
                return;
            }
            if (node is BinaryExpressionSyntax binary && !binary.IsKind(SyntaxKind.CoalesceExpression))
            {
                Walk(binary.Left);
                Walk(binary.Right);
                // Codex round 2: the operator itself runs inline, after its operands; a user-defined
                // or throwing one must not be passed by a later staged call.
                if (MayActOrThrow(binary))
                    inlineFixed = false;
                return;
            }
            if (node is PrefixUnaryExpressionSyntax unary && unary.Kind() is SyntaxKind.LogicalNotExpression
                    or SyntaxKind.UnaryMinusExpression or SyntaxKind.BitwiseNotExpression)
            {
                Walk(unary.Operand);
                if (MayActOrThrow(unary))
                    inlineFixed = false;
                return;
            }
            inlineFixed &= IsFixedOperand(node);
        }
        // #1677 (A): a staged part's temp holds its unconverted value; a user-defined conversion
        // (`A()` to int in `A() < F()`) then runs inline, after a later staged call.
        void StagedConversion(ExpressionSyntax outer, ExpressionSyntax staged)
        {
            if (HasEffectfulConversion(outer) || HasEffectfulConversion(staged))
                inlineFixed = false;
        }
        bool IsFixedOperand(ExpressionSyntax operand) => operand.DescendantNodesAndSelf()
            .OfType<ExpressionSyntax>()
            .All(part => !HasEffectfulConversion(part) && part switch
            {
                BinaryExpressionSyntax or CastExpressionSyntax or PrefixUnaryExpressionSyntax => !MayActOrThrow(part),
                ParenthesizedExpressionSyntax or PredefinedTypeSyntax => true,
                IdentifierNameSyntax or MemberAccessExpressionSyntax or GenericNameSyntax or QualifiedNameSyntax
                    when model.GetSymbolInfo(part).Symbol is INamedTypeSymbol or INamespaceSymbol => true,
                IdentifierNameSyntax when part.Parent is MemberAccessExpressionSyntax { Name: var name } && name == part => true,
                _ => IsFixedValue(part, [condition]),
            });
        Walk(condition);
        return keepsOrder;
    }

    /// <summary>
    /// Single-statement entry point for ConvertStatement switch dispatch.
    /// Used when for-loops appear as non-block bodies (e.g., if (x) for (...) ...).
    /// ConvertBlock uses ConvertForStatements directly for correct ordering.
    /// </summary>
    private StatementNode ConvertForStatement(ForStatementSyntax node)
    {
        var results = ConvertForStatements(node);
        for (int i = 0; i < results.Count - 1; i++)
            _pendingStatements.Add(results[i]);
        return results[results.Count - 1];
    }

    private List<StatementNode> ConvertForStatements(ForStatementSyntax node)
    {
        _context.RecordFeatureUsage("for");
        _context.IncrementConverted();

        // A tuple incrementor is not a numeric step. Preserve the entire loop
        // rather than moving it into a while body, where continue would skip it.
        var headerFeature = FeatureSupport.GetForHeaderPreservationFeature(node);
        if (headerFeature == "tuple-deconstruction")
        {
            _context.RecordFeatureUsage("tuple-deconstruction");
            return [PreserveRawStatement(
                GetTextSpan(node), node.ToString(), "tuple-deconstruction",
                "For loop preserved to retain atomic tuple assignment and continue semantics.",
                node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, node)];
        }

        if (headerFeature == "for")
        {
            return [PreserveRawStatement(
                GetTextSpan(node), node.ToFullString(), "for",
                "For-loop header variable storage preserved verbatim",
                node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, node)];
        }

        if (TryConvertCountedFor(node) is { } counted)
            return [.. counted.Initializers, counted.Loop];

        return [ConvertReevaluatedFor(node)];
    }

    private (ForStatementNode Loop, List<StatementNode> Initializers)? TryConvertCountedFor(ForStatementSyntax node)
    {
        if (_semanticModel == null
            || node.Declaration is not { Variables.Count: 1 } declaration
            || declaration.Type is RefTypeSyntax
            || declaration.Variables[0] is not { Initializer: { } initializer } declarator
            || _semanticModel.GetDeclaredSymbol(declarator) is not ILocalSymbol variable
            || node.Condition is not { } condition
            || node.Incrementors.Count != 1)
            return null;

        var incrementor = node.Incrementors[0];
        var (from, initialHoists) = ConvertLoopCondition(initializer.Value);
        var (test, conditionHoists) = ConvertLoopCondition(condition);
        if (conditionHoists.Count != 0)
            return null;
        var span = GetTextSpan(node);
        StatementNode? update = null;
        if (incrementor is InvocationExpressionSyntax)
        {
            var (call, hoisted) = ConvertLoopCondition(incrementor);
            if (hoisted.Count != 0)
                return null;
            update = new ExpressionStatementNode(GetTextSpan(incrementor), call);
        }
        else if (incrementor is AssignmentExpressionSyntax simple && simple.IsKind(SyntaxKind.SimpleAssignmentExpression))
        {
            var (assigned, targetHoists) = ConvertLoopCondition(simple.Left);
            var (value, valueHoists) = ConvertLoopCondition(simple.Right);
            if (targetHoists.Count != 0 || valueHoists.Count != 0)
                return null;
            update = new AssignmentStatementNode(GetTextSpan(simple), assigned, value);
        }
        if (update != null)
            return CreateLoop(update);

        if (variable.Type.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_Int64
            or SpecialType.System_UInt32 or SpecialType.System_UInt64
            or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal))
            return null;
        if (incrementor is AssignmentExpressionSyntax
            && _semanticModel.GetOperation(incrementor) is not
                Microsoft.CodeAnalysis.Operations.ICompoundAssignmentOperation
                { OperatorMethod: null, OutConversion.IsIdentity: true })
            return null;
        ExpressionSyntax? target;
        ExpressionSyntax amount;
        Ast.BinaryOperator operation;
        switch (incrementor)
        {
            case PostfixUnaryExpressionSyntax postfix when postfix.Kind() is
                SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression:
                target = postfix.Operand;
                amount = SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(1));
                operation = postfix.IsKind(SyntaxKind.PostIncrementExpression)
                    ? Ast.BinaryOperator.Add : Ast.BinaryOperator.Subtract;
                break;
            case PrefixUnaryExpressionSyntax prefix when prefix.Kind() is
                SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression:
                target = prefix.Operand;
                amount = SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(1));
                operation = prefix.IsKind(SyntaxKind.PreIncrementExpression)
                    ? Ast.BinaryOperator.Add : Ast.BinaryOperator.Subtract;
                break;
            case AssignmentExpressionSyntax assignment when assignment.Kind() is
                SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression
                or SyntaxKind.MultiplyAssignmentExpression or SyntaxKind.DivideAssignmentExpression
                or SyntaxKind.ModuloAssignmentExpression or SyntaxKind.LeftShiftAssignmentExpression
                or SyntaxKind.RightShiftAssignmentExpression or SyntaxKind.AndAssignmentExpression
                or SyntaxKind.OrAssignmentExpression or SyntaxKind.ExclusiveOrAssignmentExpression:
                target = assignment.Left;
                amount = assignment.Right;
                operation = assignment.Kind() switch
                {
                    SyntaxKind.AddAssignmentExpression => Ast.BinaryOperator.Add,
                    SyntaxKind.SubtractAssignmentExpression => Ast.BinaryOperator.Subtract,
                    SyntaxKind.MultiplyAssignmentExpression => Ast.BinaryOperator.Multiply,
                    SyntaxKind.DivideAssignmentExpression => Ast.BinaryOperator.Divide,
                    SyntaxKind.ModuloAssignmentExpression => Ast.BinaryOperator.Modulo,
                    SyntaxKind.LeftShiftAssignmentExpression => Ast.BinaryOperator.LeftShift,
                    SyntaxKind.RightShiftAssignmentExpression => Ast.BinaryOperator.RightShift,
                    SyntaxKind.AndAssignmentExpression => Ast.BinaryOperator.BitwiseAnd,
                    SyntaxKind.OrAssignmentExpression => Ast.BinaryOperator.BitwiseOr,
                    SyntaxKind.ExclusiveOrAssignmentExpression => Ast.BinaryOperator.BitwiseXor,
                    _ => throw new InvalidOperationException()
                };
                break;
            default:
                return null;
        }
        if (!SymbolEqualityComparer.Default.Equals(_semanticModel.GetSymbolInfo(target).Symbol, variable))
            return null;

        var variableReference = new ReferenceNode(GetTextSpan(target), variable.Name, isVerbatim: true);
        ExpressionNode delta;
        if (amount.SyntaxTree == _semanticModel.SyntaxTree)
        {
            var (converted, hoisted) = ConvertLoopCondition(amount);
            if (hoisted.Count != 0)
                return null;
            delta = converted;
        }
        else
            delta = new IntLiteralNode(span, 1);
        var next = new BinaryOperationNode(GetTextSpan(incrementor), operation, variableReference, delta);
        return CreateLoop(new AssignmentStatementNode(GetTextSpan(incrementor), variableReference, next));

        (ForStatementNode Loop, List<StatementNode> Initializers) CreateLoop(StatementNode update)
        {
            var bound = test is BinaryOperationNode comparison ? comparison.Right : from;
            var loop = new ForStatementNode(span, _context.GenerateId("for"), variable.Name, from, bound, null,
                ConvertEmbeddedStatement(node.Statement), new AttributeCollection(),
                GetTextSpan(declarator.Identifier), test, update, variable.Type.ToDisplayString());
            return (loop, initialHoists);
        }
    }

    private StatementNode ConvertReevaluatedFor(ForStatementSyntax node)
    {
        var span = GetTextSpan(node);
        var savedPending = new List<StatementNode>(_pendingStatements);
        _pendingStatements.Clear();
        try
        {
            var outerBody = new List<StatementNode>();
            if (node.Declaration != null)
            {
                foreach (var variable in node.Declaration.Variables)
                {
                    var value = variable.Initializer == null
                        ? null : ConvertForHeaderExpression(variable.Initializer.Value);
                    FlushPendingStatements(outerBody);
                    outerBody.Add(new BindStatementNode(GetTextSpan(variable), variable.Identifier.ValueText,
                        node.Declaration.Type.IsVar ? null : TypeMapper.CSharpToCalor(node.Declaration.Type.ToString()),
                        true, value, new AttributeCollection()));
                }
            }
            foreach (var initializer in node.Initializers)
            {
                var statement = ConvertForHeaderStatement(initializer);
                FlushPendingStatements(outerBody);
                if (statement != null) outerBody.Add(statement);
            }

            var whileBody = new List<StatementNode>();
            if (node.Incrementors.Count > 0)
            {
                var first = _context.GenerateId("_forFirst");
                var sourceNames = node.SyntaxTree.GetRoot().DescendantTokens()
                    .Where(token => token.IsKind(SyntaxKind.IdentifierToken))
                    .Select(token => token.ValueText).ToHashSet(StringComparer.Ordinal);
                while (sourceNames.Contains(first)) first += "_";
                outerBody.Add(new BindStatementNode(span, first, "bool", true,
                    new BoolLiteralNode(span, true), new AttributeCollection()));
                var increments = new List<StatementNode>();
                foreach (var incrementor in node.Incrementors)
                {
                    var statement = ConvertForHeaderStatement(incrementor);
                    FlushPendingStatements(increments);
                    if (statement != null) increments.Add(statement);
                }
                // Increment at the next iteration's start. This preserves every
                // continue, including ones inside interop, finally and using scopes.
                whileBody.Add(new IfStatementNode(span, _context.GenerateId("if"),
                    new ReferenceNode(span, first),
                    [new AssignmentStatementNode(span, new ReferenceNode(span, first), new BoolLiteralNode(span, false))],
                    [], increments, new AttributeCollection()));
            }

            if (node.Condition != null)
            {
                var condition = ConvertForHeaderExpression(node.Condition);
                FlushPendingStatements(whileBody);
                // Test positively: C# conditions may use operator true, which
                // need not agree with (or even provide) operator !.
                whileBody.Add(new IfStatementNode(span, _context.GenerateId("if"),
                    condition, [], [], [new BreakStatementNode(span)], new AttributeCollection()));
            }
            var body = ConvertEmbeddedStatement(node.Statement);
            var scopedBody = new List<StatementNode>();
            FlushPendingStatements(scopedBody);
            scopedBody.AddRange(body);
            // Body locals must not shadow names used by the relocated header.
            whileBody.Add(new IfStatementNode(span, _context.GenerateId("body"),
                new BoolLiteralNode(span, true), scopedBody, [], null, new AttributeCollection()));
            outerBody.Add(new WhileStatementNode(span, _context.GenerateId("while"),
                new BoolLiteralNode(span, true), whileBody, new AttributeCollection()));
            // Preserve the original for initializer's lexical scope without
            // adding another loop that could intercept break or continue.
            return new IfStatementNode(span, _context.GenerateId("scope"),
                new BoolLiteralNode(span, true), outerBody, [], null, new AttributeCollection());
        }
        finally
        {
            _pendingStatements.Clear();
            _pendingStatements.AddRange(savedPending);
        }
    }

    private ExpressionNode ConvertForHeaderExpression(ExpressionSyntax expression)
    {
        if (!RequiresExactForHeaderEvaluation(expression))
            return ConvertExpression(expression);

        var containsUpdate = expression.DescendantNodesAndSelf().Any(part =>
            part is AssignmentExpressionSyntax
            || part.IsKind(SyntaxKind.PreIncrementExpression) || part.IsKind(SyntaxKind.PreDecrementExpression)
            || part.IsKind(SyntaxKind.PostIncrementExpression) || part.IsKind(SyntaxKind.PostDecrementExpression));
        if (!containsUpdate)
        {
            var (converted, hoisted) = ConvertLoopCondition(expression);
            if (hoisted.Count == 0 && !EmitterMayHoist(converted))
                return converted;
        }

        // 0.30 has no inline raw C# expression; keep the containing member as C# to retain the
        // header's evaluation order and conditional execution.
        throw EscalateExpression(expression, "for");
    }

    private StatementNode? ConvertForHeaderStatement(ExpressionSyntax expression)
    {
        var target = expression switch
        {
            PostfixUnaryExpressionSyntax postfix => postfix.Operand,
            PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.PreIncrementExpression)
                || prefix.IsKind(SyntaxKind.PreDecrementExpression) => prefix.Operand,
            AssignmentExpressionSyntax assignment when !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                => assignment.Left,
            _ => null
        };
        var type = target == null ? null : _semanticModel?.GetTypeInfo(target).Type;
        if (expression is AwaitExpressionSyntax
            || expression is InvocationExpressionSyntax { Expression: not IdentifierNameSyntax }
            || RequiresExactForHeaderEvaluation(expression, statementRoot: true)
            || target != null && (target is not IdentifierNameSyntax || type?.SpecialType is not
                (SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_UInt32
                or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double
                or SpecialType.System_Decimal)))
        {
            return PreserveRawStatement(
                GetTextSpan(expression), expression + ";", "for",
                "For-header operation preserved verbatim to retain overloads, narrowing and evaluation order",
                expression.GetLocation().GetLineSpan().StartLinePosition.Line + 1, expression);
        }
        return ConvertExpressionToStatement(expression, GetTextSpan(expression));
    }

    private static bool RequiresExactForHeaderEvaluation(ExpressionSyntax expression, bool statementRoot = false)
        => expression.DescendantNodesAndSelf().Any(part =>
            part is ConditionalExpressionSyntax or ConditionalAccessExpressionSyntax
                or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax or ElementAccessExpressionSyntax
            || part.IsKind(SyntaxKind.LogicalAndExpression) || part.IsKind(SyntaxKind.LogicalOrExpression)
            || part.IsKind(SyntaxKind.CoalesceExpression)
            || (!statementRoot || part != expression) && (part is AssignmentExpressionSyntax or InvocationExpressionSyntax
                || part.IsKind(SyntaxKind.PreIncrementExpression) || part.IsKind(SyntaxKind.PreDecrementExpression)
                || part.IsKind(SyntaxKind.PostIncrementExpression) || part.IsKind(SyntaxKind.PostDecrementExpression)));

    private ForeachStatementNode ConvertForEachStatement(ForEachStatementSyntax node)
    {
        _context.RecordFeatureUsage("foreach");
        _context.IncrementConverted();

        var id = _context.GenerateId("each");
        var varType = TypeMapper.CSharpToCalor(node.Type.ToString());
        var varName = node.Identifier.Text;
        var collection = ConvertExpression(node.Expression);

        // Convert block-level collections to inline §NEW for foreach collection
        if (collection is ListCreationNode or DictionaryCreationNode or SetCreationNode)
        {
            collection = ConvertBlockLevelCollectionToNew(collection, TypeMapper.CSharpToCalor(node.Type.ToString()));
        }

        var body = ConvertEmbeddedStatement(node.Statement);

        return new ForeachStatementNode(
            GetTextSpan(node),
            id,
            varName,
            varType,
            collection,
            body,
            new AttributeCollection());
    }

    private StatementNode ConvertForEachDeconstruction(ForEachVariableStatementSyntax node)
    {
        if (node.AwaitKeyword != default
            || node.Variable is not DeclarationExpressionSyntax
            {
                Type: IdentifierNameSyntax { Identifier.ValueText: "var" },
                Designation: ParenthesizedVariableDesignationSyntax { Variables.Count: 2 } names
            }
            || names.Variables[0] is not SingleVariableDesignationSyntax key
            || names.Variables[1] is not SingleVariableDesignationSyntax value)
        {
            return PreserveRawStatement(
                GetTextSpan(node), node.ToFullString(), "tuple-deconstruction",
                "Only synchronous two-name var foreach deconstruction has a native each header.",
                node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, node);
        }
        _context.RecordFeatureUsage("foreach");
        _context.RecordFeatureUsage("tuple-deconstruction");
        _context.IncrementConverted();
        var (collection, hoisted) = ConvertLoopCondition(node.Expression);
        if (hoisted.Count > 0)
            throw EscalateExpression(node.Expression, "foreach-collection-order");
        return new DictionaryForeachNode(GetTextSpan(node), _context.GenerateId("each"),
            key.Identifier.ValueText, value.Identifier.ValueText, collection,
            ConvertEmbeddedStatement(node.Statement), new AttributeCollection(),
            GetTextSpan(key.Identifier), GetTextSpan(value.Identifier));
    }

    private WhileStatementNode ConvertWhileStatement(WhileStatementSyntax node)
    {
        _context.RecordFeatureUsage("while");
        _context.IncrementConverted();

        var id = _context.GenerateId("while");
        var (condition, hoisted) = ConvertLoopCondition(node.Condition);
        var body = ConvertEmbeddedStatement(node.Statement);

        if (hoisted.Count > 0)
        {
            // #1632 audit: C# evaluates the condition before every iteration, so what converting
            // it hoisted runs inside the loop: while (true) { hoisted; if (!condition) break; body }.
            // A `continue` in the body goes back to the hoisted statements, as in C#.
            var span = GetTextSpan(node);
            var (before, pattern) = SplitConditionHoists(hoisted);
            var loopBody = new List<StatementNode>(before)
            {
                // Test positively: C# conditions may use operator true.
                new IfStatementNode(span, _context.GenerateId("if"), condition, [], [],
                    [new BreakStatementNode(span)], new AttributeCollection()),
            };
            loopBody.AddRange(pattern);
            loopBody.AddRange(body);
            return new WhileStatementNode(span, id, new BoolLiteralNode(span, true), loopBody, new AttributeCollection());
        }

        return new WhileStatementNode(
            GetTextSpan(node),
            id,
            condition,
            body,
            new AttributeCollection());
    }

    /// <summary>
    /// #1632 audit: converts a loop condition apart from the enclosing statement's pending
    /// statements, returning what it hoisted. Those statements would otherwise run once, before
    /// the loop.
    /// </summary>
    private (ExpressionNode Condition, List<StatementNode> Hoisted) ConvertLoopCondition(ExpressionSyntax condition)
    {
        var enclosing = _pendingStatements.ToList();
        _pendingStatements.Clear();
        try
        {
            var converted = ConvertExpression(condition);
            return (converted, _pendingStatements.ToList());
        }
        finally
        {
            _pendingStatements.Clear();
            _pendingStatements.AddRange(enclosing);
        }
    }

    private DoWhileStatementNode ConvertDoWhileStatement(DoStatementSyntax node)
    {
        _context.RecordFeatureUsage("do-while");
        _context.IncrementConverted();

        var id = _context.GenerateId("do");
        var (condition, hoisted) = ConvertLoopCondition(node.Condition);
        // #1632 audit: the condition runs after every iteration, and a `continue` jumps straight
        // to it, so statements it hoists have no faithful place; the loop stays C#.
        if (hoisted.Count > 0)
            throw EscalateExpression(node.Condition, "compound-assignment-order");
        var body = ConvertEmbeddedStatement(node.Statement);

        return new DoWhileStatementNode(
            GetTextSpan(node),
            id,
            body,
            condition,
            new AttributeCollection());
    }

    private TryStatementNode ConvertTryStatement(TryStatementSyntax node)
    {
        _context.RecordFeatureUsage("try-catch");
        _context.IncrementConverted();

        var id = _context.GenerateId("try");
        var tryBody = ConvertBlock(node.Block);
        var catches = node.Catches.Select(ConvertCatchClause).ToList();
        var finallyBody = node.Finally != null ? ConvertBlock(node.Finally.Block) : null;

        return new TryStatementNode(
            GetTextSpan(node),
            id,
            tryBody,
            catches,
            finallyBody,
            new AttributeCollection());
    }

    private CatchClauseNode ConvertCatchClause(CatchClauseSyntax node)
    {
        var exceptionType = node.Declaration?.Type.ToString();
        var varName = node.Declaration?.Identifier.Text;
        ExpressionNode? filter = null;
        if (node.Filter?.FilterExpression is { } filterExpression)
        {
            // #1632 audit: a filter runs only when an exception reaches it; statements it would
            // hoist have no place ahead of the try, so the statement stays C#.
            var (converted, hoisted) = ConvertLoopCondition(filterExpression);
            if (hoisted.Count > 0)
                throw EscalateExpression(filterExpression, "compound-assignment-order");
            filter = converted;
        }
        var body = ConvertBlock(node.Block);

        return new CatchClauseNode(
            GetTextSpan(node),
            exceptionType,
            varName,
            filter,
            body,
            new AttributeCollection());
    }

    private UsingStatementNode ConvertUsingStatement(UsingStatementSyntax node, int resourceIndex = 0)
    {
        _context.RecordFeatureUsage("using-statement");
        _context.IncrementConverted();

        string? variableName = null;
        string? variableType = null;
        ExpressionNode resource;

        // Handle using with declaration: using (var reader = new StreamReader(...))
        if (node.Declaration != null)
        {
            variableType = node.Declaration.Type.IsVar
                ? null
                : TypeMapper.CSharpToCalor(node.Declaration.Type.ToString());

            if (node.Declaration.Variables.Count > 0)
            {
                var variable = node.Declaration.Variables[resourceIndex];
                variableName = variable.Identifier.ValueText;
                resource = variable.Initializer != null
                    ? ConvertExpression(variable.Initializer.Value)
                    : new ReferenceNode(GetTextSpan(variable), variableName, isVerbatim: true);
            }
            else
            {
                resource = new ReferenceNode(GetTextSpan(node), "unknown");
            }
        }
        // Handle using with expression: using (expression)
        else if (node.Expression != null)
        {
            resource = ConvertExpression(node.Expression);
        }
        else
        {
            resource = new ReferenceNode(GetTextSpan(node), "unknown");
        }

        // #1677: what converting the resource hoisted (a lambda or chain temp) runs before the
        // `using`, as the resource does. The body starts each of its statements with no pending
        // hoists, which dropped these and left an undeclared temp.
        var resourceHoists = new List<StatementNode>(_pendingStatements);
        _pendingStatements.Clear();
        List<StatementNode> body;
        try
        {
            if (node.Declaration != null && resourceIndex + 1 < node.Declaration.Variables.Count)
            {
                // Nested usings acquire left-to-right and dispose right-to-left, even on failure.
                var nested = ConvertUsingStatement(node, resourceIndex + 1);
                body = [.. _pendingStatements, nested];
            }
            else
            {
                body = ConvertEmbeddedStatement(node.Statement);
            }
        }
        finally
        {
            _pendingStatements.Clear();
            _pendingStatements.AddRange(resourceHoists);
        }

        return new UsingStatementNode(
            GetTextSpan(node),
            _context.GenerateId("use"),
            variableName,
            variableType,
            resource,
            body);
    }

    private ThrowStatementNode ConvertThrowStatement(ThrowStatementSyntax node)
    {
        _context.IncrementConverted();

        var exception = node.Expression != null
            ? ConvertExpression(node.Expression)
            : null;

        return new ThrowStatementNode(GetTextSpan(node), exception);
    }

    private StatementNode ConvertBlockAsStatement(BlockSyntax block)
    {
        return PreserveRawStatement(
            GetTextSpan(block), block.ToFullString(),
            "standalone-block",
            $"Standalone block preserved as raw C#: {TruncateForMessage(block.ToString())}",
            block.GetLocation().GetLineSpan().StartLinePosition.Line + 1, block);
    }

    private MatchStatementNode ConvertSwitchStatement(SwitchStatementSyntax node)
    {
        _context.RecordFeatureUsage("switch");
        _context.IncrementConverted();

        var id = _context.GenerateId("match");
        var target = ConvertExpression(node.Expression);
        var cases = new List<MatchCaseNode>();

        // Infer enum type prefix from qualified case labels
        var enumTypePrefix = InferEnumTypePrefixFromSwitchSections(node.Sections);

        foreach (var section in node.Sections)
        {
            foreach (var label in section.Labels)
            {
                // #774: an unrecognized label kind (e.g. a pattern case label)
                // must never broaden to a wildcard that matches everything —
                // escalate the containing member to §CSHARP interop instead.
                PatternNode pattern = label switch
                {
                    CaseSwitchLabelSyntax caseLabel => ConvertCaseLabelWithEnumPrefix(caseLabel, enumTypePrefix),
                    DefaultSwitchLabelSyntax => new WildcardPatternNode(GetTextSpan(label)),
                    _ => throw EscalateExpression(label, "unsupported-switch-label")
                };

                // #1632: a section's statements form one scope, so a statement hoisted while
                // converting one of them lands right before it, inside the section.
                var body = ConvertStatementList(section.Statements
                    .Where(s => s is not BreakStatementSyntax { Name: null }));

                cases.Add(new MatchCaseNode(GetTextSpan(section), pattern, guard: null, body));
            }
        }

        return new MatchStatementNode(GetTextSpan(node), id, target, cases, new AttributeCollection());
    }

    private MatchExpressionNode ConvertSwitchExpression(SwitchExpressionSyntax node)
    {
        _context.RecordFeatureUsage("switch-expression");
        _context.IncrementConverted();

        var id = _context.GenerateId("match");
        var target = ConvertExpression(node.GoverningExpression);
        var cases = new List<MatchCaseNode>();

        // Infer the enum type prefix from qualified constant patterns (e.g., MyEnum.Value1).
        // This is used to qualify bare identifiers (e.g., Value1 from 'using static MyEnum')
        // so the generated C# compiles without needing the using static directive.
        var enumTypePrefix = InferEnumTypePrefixFromArms(node.Arms);

        foreach (var arm in node.Arms)
        {
            var pattern = ConvertSwitchArmPattern(arm.Pattern, enumTypePrefix);
            ExpressionNode? guard = null;
            if (arm.WhenClause != null)
            {
                // #1632 audit: a guard runs only when its pattern matches; statements it would
                // hoist have no place ahead of the switch, so the expression stays C#.
                var (converted, hoisted) = ConvertLoopCondition(arm.WhenClause.Condition);
                if (hoisted.Count > 0)
                    throw EscalateExpression(arm.WhenClause, "compound-assignment-order");
                guard = converted;
            }

            // Save/restore _pendingStatements so hoisted bindings from the arm expression
            // stay inside the arm body, not leaking before the match arms
            var savedPending = new List<StatementNode>(_pendingStatements);
            _pendingStatements.Clear();

            List<StatementNode> body;
            try
            {
                var armExpr = ConvertExpression(arm.Expression);
                // Native collection initializers can stay in their selected expression arm.
                armExpr = IsInlineCollection(armExpr)
                    ? ConvertBlockLevelCollectionToNew(armExpr, ExtractTypeHint(arm.Expression))
                    : HoistIfComplex(armExpr, GetTextSpan(arm.Expression));
                body = new List<StatementNode>(_pendingStatements);
                body.Add(new ReturnStatementNode(GetTextSpan(arm.Expression), armExpr));
            }
            finally
            {
                _pendingStatements.Clear();
                _pendingStatements.AddRange(savedPending);
            }

            cases.Add(new MatchCaseNode(GetTextSpan(arm), pattern, guard, body));
        }

        return new MatchExpressionNode(GetTextSpan(node), id, target, cases, new AttributeCollection());
    }

    /// <summary>
    /// Converts a case label, qualifying bare identifiers with an enum type prefix if available.
    /// </summary>
    private PatternNode ConvertCaseLabelWithEnumPrefix(CaseSwitchLabelSyntax caseLabel, string? enumTypePrefix)
    {
        if (enumTypePrefix != null
            && caseLabel.Value is IdentifierNameSyntax identifier
            && identifier.Identifier.Text.Length > 0
            && char.IsUpper(identifier.Identifier.Text[0]))
        {
            var qualifiedName = $"{enumTypePrefix}.{identifier.Identifier.Text}";
            return new LiteralPatternNode(GetTextSpan(caseLabel), new ReferenceNode(GetTextSpan(caseLabel), qualifiedName));
        }

        return new LiteralPatternNode(GetTextSpan(caseLabel), ConvertExpression(caseLabel.Value));
    }

    /// <summary>
    /// Infers the enum type prefix from qualified case labels in switch statement sections.
    /// </summary>
    private static string? InferEnumTypePrefixFromSwitchSections(SyntaxList<SwitchSectionSyntax> sections)
    {
        foreach (var section in sections)
        {
            foreach (var label in section.Labels)
            {
                if (label is CaseSwitchLabelSyntax { Value: MemberAccessExpressionSyntax memberAccess })
                {
                    return memberAccess.Expression.ToString();
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Infers the enum type prefix from qualified member access patterns in switch arms.
    /// If any arm uses EnumType.Value, returns "EnumType"; otherwise null.
    /// </summary>
    private static string? InferEnumTypePrefixFromArms(SeparatedSyntaxList<SwitchExpressionArmSyntax> arms)
    {
        foreach (var arm in arms)
        {
            if (arm.Pattern is ConstantPatternSyntax { Expression: MemberAccessExpressionSyntax memberAccess })
            {
                // Found a qualified reference like EnumType.Value — extract the type
                return memberAccess.Expression.ToString();
            }
        }
        return null;
    }

    /// <summary>
    /// Converts a switch arm pattern, optionally qualifying bare identifiers with an enum type prefix.
    /// </summary>
    private PatternNode ConvertSwitchArmPattern(PatternSyntax pattern, string? enumTypePrefix)
    {
        // If the pattern is a bare identifier constant and we have an inferred enum type, qualify it
        if (enumTypePrefix != null
            && pattern is ConstantPatternSyntax { Expression: IdentifierNameSyntax identifier }
            && char.IsUpper(identifier.Identifier.Text[0]))
        {
            var qualifiedName = $"{enumTypePrefix}.{identifier.Identifier.Text}";
            return new LiteralPatternNode(GetTextSpan(pattern), new ReferenceNode(GetTextSpan(pattern), qualifiedName));
        }

        return ConvertPattern(pattern);
    }

    private PatternNode ConvertPattern(PatternSyntax pattern)
    {
        var span = GetTextSpan(pattern);

        return pattern switch
        {
            // Discard pattern: _
            DiscardPatternSyntax => new WildcardPatternNode(span),

            // Constant pattern: 1, "hello", null
            ConstantPatternSyntax constant => new LiteralPatternNode(span, ConvertExpression(constant.Expression)),

            // Var pattern: var x
            VarPatternSyntax varPattern when varPattern.Designation is SingleVariableDesignationSyntax single =>
                new VarPatternNode(span, single.Identifier.Text),

            // Declaration pattern: string s, Type name.
            // #774: keep the type test — collapsing to a bare VarPatternNode would
            // broaden the arm to match every value and drop the runtime type check.
            DeclarationPatternSyntax declPattern when declPattern.Designation is SingleVariableDesignationSyntax singleDecl =>
                new TypePatternNode(span, declPattern.Type.ToString(), singleDecl.Identifier.Text),

            // Declaration pattern with a discard designation: Type _
            DeclarationPatternSyntax declDiscard when declDiscard.Designation is DiscardDesignationSyntax =>
                new TypePatternNode(span, declDiscard.Type.ToString(), null),

            // Relational pattern: > 0, < 100, >= 10, <= 50
            RelationalPatternSyntax relPattern => ConvertRelationalPattern(relPattern),

            // Type pattern: string, int (without variable).
            // #774: preserve the type test as a dedicated type-pattern node.
            TypePatternSyntax typePattern =>
                new TypePatternNode(span, typePattern.Type.ToString(), null),

            // Property pattern: { Length: > 5 }
            RecursivePatternSyntax recursivePattern => ConvertRecursivePattern(recursivePattern),

            // Binary patterns: and, or
            BinaryPatternSyntax binaryPattern => ConvertBinaryPattern(binaryPattern),

            // Unary pattern: not X
            UnaryPatternSyntax { OperatorToken.Text: "not" } unaryPattern =>
                new NegatedPatternNode(span, ConvertPattern(unaryPattern.Pattern)),

            // Parenthesized pattern: (pattern)
            ParenthesizedPatternSyntax parenPattern => ConvertPattern(parenPattern.Pattern),

            // List pattern: [a, b, ..rest]
            ListPatternSyntax listPattern => ConvertListPattern(listPattern),

            // Default fallback: use wildcard to ensure valid Calor
            _ => HandleUnsupportedPattern(pattern, "unknown-pattern")
        };
    }

    private RelationalPatternNode ConvertRelationalPattern(RelationalPatternSyntax relPattern)
    {
        var span = GetTextSpan(relPattern);
        var value = ConvertExpression(relPattern.Expression);

        // Convert C# operator token to Calor operator string
        var opString = relPattern.OperatorToken.Kind() switch
        {
            SyntaxKind.LessThanToken => "lt",
            SyntaxKind.LessThanEqualsToken => "lte",
            SyntaxKind.GreaterThanToken => "gt",
            SyntaxKind.GreaterThanEqualsToken => "gte",
            _ => relPattern.OperatorToken.Text
        };

        return new RelationalPatternNode(span, opString, value);
    }

    private PatternNode ConvertBinaryPattern(BinaryPatternSyntax binaryPattern)
    {
        var span = GetTextSpan(binaryPattern);
        var left = ConvertPattern(binaryPattern.Left);
        var right = ConvertPattern(binaryPattern.Right);

        return binaryPattern.OperatorToken.Kind() switch
        {
            SyntaxKind.OrKeyword => new OrPatternNode(span, left, right),
            SyntaxKind.AndKeyword => new AndPatternNode(span, left, right),
            _ => HandleUnsupportedPattern(binaryPattern, $"binary pattern ({binaryPattern.OperatorToken.Text})")
        };
    }

    private ListPatternNode ConvertListPattern(ListPatternSyntax listPattern)
    {
        var span = GetTextSpan(listPattern);
        var patterns = new List<PatternNode>();
        VarPatternNode? slicePattern = null;
        int sliceIndex = -1;

        foreach (var subPattern in listPattern.Patterns)
        {
            if (subPattern is SlicePatternSyntax slice)
            {
                // Record the position where the slice appears among non-slice patterns
                sliceIndex = patterns.Count;

                // ..var rest or just ..
                if (slice.Pattern != null)
                {
                    var sliceSpan = GetTextSpan(slice);
                    if (slice.Pattern is VarPatternSyntax varPat &&
                        varPat.Designation is SingleVariableDesignationSyntax singleVar)
                    {
                        slicePattern = new VarPatternNode(sliceSpan, singleVar.Identifier.Text);
                    }
                    else if (slice.Pattern is DeclarationPatternSyntax declPat &&
                             declPat.Designation is SingleVariableDesignationSyntax singleDecl)
                    {
                        slicePattern = new VarPatternNode(sliceSpan, singleDecl.Identifier.Text);
                    }
                    else
                    {
                        // #774: a slice carrying an inner sub-pattern (e.g. `..[1,2]`)
                        // encodes a constraint on the remaining elements. Discarding
                        // it would broaden the match, so escalate to interop rather
                        // than silently dropping the sub-pattern.
                        throw EscalateExpression(slice, "unsupported-slice-subpattern");
                    }
                }
                else
                {
                    // Bare .. (no binding)
                    slicePattern = new VarPatternNode(GetTextSpan(slice), "_");
                }
            }
            else
            {
                patterns.Add(ConvertPattern(subPattern));
            }
        }

        return new ListPatternNode(span, patterns, slicePattern, sliceIndex);
    }

    /// <summary>
    /// Converts "expr is [pattern]" into a match expression: expr switch { [pattern] => true, _ => false }.
    /// </summary>
    private ExpressionNode ConvertListPatternIsExpression(
        IsPatternExpressionSyntax isPattern, ExpressionNode left, ListPatternSyntax listPat)
    {
        var span = GetTextSpan(isPattern);
        _context.RecordFeatureUsage("list-pattern");
        return ConvertListPatternToMatchExpression(listPat, left);
    }

    /// <summary>
    /// Wraps a list pattern as a match expression: subject switch { [pattern] => true, _ => false }.
    /// </summary>
    private ExpressionNode ConvertListPatternToMatchExpression(PatternSyntax listPat, ExpressionNode subject)
    {
        var span = GetTextSpan(listPat);
        var id = _context.GenerateId("lp");
        var listPatternNode = ConvertListPattern((ListPatternSyntax)listPat);
        var trueCase = new MatchCaseNode(span, listPatternNode, null,
            new StatementNode[] { new ReturnStatementNode(span, new BoolLiteralNode(span, true)) });
        var falseCase = new MatchCaseNode(span, new WildcardPatternNode(span), null,
            new StatementNode[] { new ReturnStatementNode(span, new BoolLiteralNode(span, false)) });
        return new MatchExpressionNode(span, id, subject,
            new[] { trueCase, falseCase }, new AttributeCollection());
    }

    private PatternNode ConvertRecursivePattern(RecursivePatternSyntax pattern)
    {
        var span = GetTextSpan(pattern);

        // Handle property pattern: { Length: > 5 }
        if (pattern.PropertyPatternClause != null)
        {
            var typeName = pattern.Type?.ToString();
            var matches = new List<PropertyMatchNode>();

            foreach (var subpattern in pattern.PropertyPatternClause.Subpatterns)
            {
                if (subpattern.NameColon != null)
                {
                    var propName = subpattern.NameColon.Name.Identifier.Text;
                    var propPattern = ConvertPattern(subpattern.Pattern);
                    matches.Add(new PropertyMatchNode(GetTextSpan(subpattern), propName, propPattern));
                }
            }

            return new PropertyPatternNode(span, typeName, matches);
        }

        // Handle positional pattern: Point(x, y)
        if (pattern.PositionalPatternClause != null)
        {
            var typeName = pattern.Type?.ToString() ?? "";
            var patterns = pattern.PositionalPatternClause.Subpatterns
                .Select(sp => ConvertPattern(sp.Pattern))
                .ToList();

            return new PositionalPatternNode(span, typeName, patterns);
        }

        // Type pattern with no destructuring: `Type name` or `Type`.
        // #774: preserve the type test — a bare var/literal pattern would drop it
        // and broaden the arm to match every value.
        if (pattern.Type != null)
        {
            var designation = pattern.Designation as SingleVariableDesignationSyntax;
            return new TypePatternNode(span, pattern.Type.ToString(), designation?.Identifier.Text);
        }

        // Complex recursive pattern without a clear type — escalate the containing
        // member to §CSHARP interop rather than broadening to a wildcard (#774).
        return HandleUnsupportedPattern(pattern, "complex-recursive-pattern");
    }

    private PatternNode HandleUnsupportedPattern(PatternSyntax pattern, string description)
    {
        // #774: an unsupported pattern must never broaden to a wildcard (which
        // silently changes which arm matches). Escalate the containing member to
        // §CSHARP interop so the original semantics are preserved verbatim.
        throw EscalateExpression(pattern, description);
    }

    private ExpressionNode ConvertExpression(ExpressionSyntax expression)
    {
        if (_conditionalRegionDepth > 0 && expression is AnonymousFunctionExpressionSyntax)
        {
            // Deferred bodies own their statement context; the receiver/argument
            // containing the delegate must not constrain work done on invocation.
            var enclosingDepth = _conditionalRegionDepth;
            _conditionalRegionDepth = 0;
            try
            {
                return ConvertExpressionCore(expression);
            }
            finally
            {
                _conditionalRegionDepth = enclosingDepth;
            }
        }
        return _conditionalRegionDepth > 0
            ? ConvertConditionalRegion(expression, () => ConvertExpressionCore(expression))
            : ConvertExpressionCore(expression);
    }

    private ExpressionNode ConvertExpressionCore(ExpressionSyntax expression)
    {
        _context.Stats.ExpressionsConverted++;

        if (_conditionalRegionDepth == 0
            && expression is ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax
                or InitializerExpressionSyntax { RawKind: (int)SyntaxKind.ArrayInitializerExpression }
                or ElementAccessExpressionSyntax
            && HasStatementTemporaryContext(expression)
            && expression.DescendantNodesAndSelf(node => node is not AnonymousFunctionExpressionSyntax)
                .Any(node => node.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PostIncrementExpression
                    or SyntaxKind.PreDecrementExpression or SyntaxKind.PostDecrementExpression))
            return ConvertEagerArrayUpdate(expression);

        if (_conditionalRegionDepth > 0 && expression is InvocationExpressionSyntax conditionalInvocation &&
            conditionalInvocation.ArgumentList.Arguments.Any(argument =>
                argument.Expression is DeclarationExpressionSyntax declaration
                && !_loweredOutDeclarations.Contains(declaration)))
            return PreserveConditionalOperand(expression);

        if (_conditionalRegionDepth > 0 &&
            expression is ArrayCreationExpressionSyntax { Initializer: null } sizedArray &&
            // #1132: an array element's size is written in place (quoted), never hoisted.
            expression.Parent is not InitializerExpressionSyntax { RawKind: (int)SyntaxKind.ArrayInitializerExpression } &&
            sizedArray.Type.RankSpecifiers.SelectMany(rank => rank.Sizes).Any(size =>
                size is not IdentifierNameSyntax &&
                size is not LiteralExpressionSyntax { Token.Value: int }))
            return PreserveConditionalOperand(expression);

        // #1132: an object initializer that is an array element stays native - the
        // emitter writes it on the element's line (`§NEW{T} A = x §/NEW`), in place.
        if (_conditionalRegionDepth > 0 &&
            (expression is AssignmentExpressionSyntax ||
             (expression is ObjectCreationExpressionSyntax { Initializer: not null } ||
              expression is ImplicitObjectCreationExpressionSyntax { Initializer: not null })
             && expression.Parent is not InitializerExpressionSyntax { RawKind: (int)SyntaxKind.ArrayInitializerExpression }))
        {
            return PreserveConditionalOperand(expression);
        }

        try
        {
            return expression switch
            {
                LiteralExpressionSyntax literal => ConvertLiteral(literal),
                IdentifierNameSyntax identifier when ConstantLocalValue(identifier) is { } constant => constant,
                IdentifierNameSyntax identifier => new ReferenceNode(GetTextSpan(identifier), identifier.Identifier.ValueText,
                    identifier.Identifier.Text.StartsWith('@')),
                BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalAndExpression) ||
                    binary.IsKind(SyntaxKind.LogicalOrExpression) || binary.IsKind(SyntaxKind.CoalesceExpression) =>
                    ConvertConditionalRegion(binary, () => ConvertBinaryExpression(binary)),
                BinaryExpressionSyntax binary => ConvertBinaryExpression(binary),
                PrefixUnaryExpressionSyntax addrOf when addrOf.IsKind(SyntaxKind.AddressOfExpression) => ConvertAddressOfExpression(addrOf),
                PrefixUnaryExpressionSyntax deref when deref.IsKind(SyntaxKind.PointerIndirectionExpression) => ConvertPointerDereferenceExpression(deref),
                PrefixUnaryExpressionSyntax indexFromEnd when indexFromEnd.IsKind(SyntaxKind.IndexExpression) => ConvertIndexFromEndExpression(indexFromEnd),
                PrefixUnaryExpressionSyntax prefix => ConvertPrefixUnaryExpression(prefix),
                PostfixUnaryExpressionSyntax postfix => ConvertPostfixUnaryExpression(postfix),
                ParenthesizedExpressionSyntax paren => ConvertExpression(paren.Expression),
                InvocationExpressionSyntax invocation => ConvertInvocationExpression(invocation),
                MemberAccessExpressionSyntax memberAccess => ConvertMemberAccessExpression(memberAccess),
                ObjectCreationExpressionSyntax objCreation => ConvertObjectCreation(objCreation),
                ThisExpressionSyntax => new ThisExpressionNode(GetTextSpan(expression)),
                BaseExpressionSyntax => new BaseExpressionNode(GetTextSpan(expression)),
                ConditionalExpressionSyntax conditional =>
                    ConvertConditionalRegion(conditional, () => ConvertConditionalExpression(conditional)),
                ArrayCreationExpressionSyntax arrayCreation => ConvertArrayCreation(arrayCreation),
                ImplicitArrayCreationExpressionSyntax implicitArray => ConvertImplicitArrayCreation(implicitArray),
                ElementAccessExpressionSyntax elementAccess => ConvertElementAccess(elementAccess),
                LambdaExpressionSyntax lambda => ConvertLambdaExpression(lambda),
                AwaitExpressionSyntax awaitExpr => ConvertAwaitExpression(awaitExpr),
                InterpolatedStringExpressionSyntax interpolated => ConvertTargetTypedInterpolatedString(interpolated),
                ConditionalAccessExpressionSyntax condAccess =>
                    ConvertConditionalRegion(condAccess, () => ConvertConditionalAccess(condAccess)),
                CastExpressionSyntax cast => ConvertCastExpression(cast),
                IsPatternExpressionSyntax isPattern => ConvertIsPatternExpression(isPattern),
                CollectionExpressionSyntax collection => ConvertCollectionExpression(collection),
                ImplicitObjectCreationExpressionSyntax implicitNew => ConvertImplicitObjectCreation(implicitNew),
                SwitchExpressionSyntax switchExpr => ConvertSwitchExpression(switchExpr),
                ThrowExpressionSyntax throwExpr => ConvertThrowExpression(throwExpr),
                DefaultExpressionSyntax defaultExpr => ConvertDefaultExpression(defaultExpr),
                AnonymousObjectCreationExpressionSyntax anonObj => ConvertAnonymousObjectCreation(anonObj),
                QueryExpressionSyntax queryExpr => ConvertQueryExpression(queryExpr),
                InitializerExpressionSyntax initExpr => ConvertInitializerExpression(initExpr),
                TypeOfExpressionSyntax typeOf => new TypeOfExpressionNode(GetTextSpan(typeOf), TypeMapper.CSharpToCalor(typeOf.Type.ToString())),
                GenericNameSyntax generic => new ReferenceNode(GetTextSpan(generic),
                    $"{generic.Identifier.Text}<{string.Join(", ", generic.TypeArgumentList.Arguments.Select(a => TypeMapper.CSharpToCalor(a.ToString())))}>"),
                PredefinedTypeSyntax predefined => new ReferenceNode(GetTextSpan(predefined), predefined.Keyword.Text),
                DeclarationExpressionSyntax declExpr => ConvertDeclarationExpression(declExpr),
                AssignmentExpressionSyntax assignExpr => ConvertAssignmentExpression(assignExpr),
                TupleExpressionSyntax tupleExpr => ConvertTupleExpression(tupleExpr),
                StackAllocArrayCreationExpressionSyntax stackAlloc => ConvertStackAllocExpression(stackAlloc),
                ImplicitStackAllocArrayCreationExpressionSyntax implicitStackAlloc => ConvertImplicitStackAllocExpression(implicitStackAlloc),
                SizeOfExpressionSyntax sizeOf => ConvertSizeOfExpression(sizeOf),
                RangeExpressionSyntax rangeExpr => ConvertRangeExpression(rangeExpr),
                WithExpressionSyntax withExpr => ConvertWithExpression(withExpr),
                CheckedExpressionSyntax checkedExpr => ConvertCheckedExpression(checkedExpr),
                AnonymousMethodExpressionSyntax anonMethod => ConvertAnonymousMethodExpression(anonMethod),
                // #943 (D1 RO-UNS-1): `=> ref a[0]` is preserved as block-bodied ref returns are.
                RefExpressionSyntax refExpr => throw EscalateExpression(refExpr, "ref-parameter"),
                AliasQualifiedNameSyntax aliasName =>
                    throw EscalateExpression(aliasName, "alias-qualified-value", preserveMember: true),
                QualifiedNameSyntax qualifiedName => new ReferenceNode(GetTextSpan(qualifiedName), qualifiedName.ToString()),
                ImplicitElementAccessSyntax implicitElement =>
                    new ArrayAccessNode(GetTextSpan(implicitElement),
                        new ThisExpressionNode(GetTextSpan(implicitElement)),
                        ConvertExpression(implicitElement.ArgumentList.Arguments[0].Expression)),
                MakeRefExpressionSyntax makeRef => throw EscalateExpression(makeRef, "typed-reference", preserveMember: true),
                RefValueExpressionSyntax refValue => throw EscalateExpression(refValue, "typed-reference", preserveMember: true),
                RefTypeExpressionSyntax refType => throw EscalateExpression(refType, "typed-reference", preserveMember: true),
                _ => CreateFallbackExpression(expression, "unknown-expression")
            };
        }

        catch (Exception ex) when (ex is not MemberInteropEscalationException && _context.ShouldPreserveCSharp)
        {
            // A crash while converting an expression is a loss like any other
            // unsupported expression: escalate to the nearest complete
            // statement/member boundary so the original C# is preserved
            // verbatim (#770), instead of emitting parse-valid §ERR poison.
            _context.IncrementSkipped();
            throw EscalateExpression(expression, "conversion-error");
        }
    }

    private ExpressionNode ConvertConditionalRegion(ExpressionSyntax expression, Func<ExpressionNode> convert)
    {
        var enclosingPending = _pendingStatements.ToList();
        _pendingStatements.Clear();
        var succeeded = false;
        var enclosingDepth = _conditionalRegionDepth++;
        try
        {
            var result = convert();
            var safeRootDecomposition = enclosingDepth == 0 &&
                (expression is ConditionalExpressionSyntax ||
                 expression is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.CoalesceExpression)) &&
                IsCompleteStatementValue(expression) &&
                _pendingStatements.Count >= 2 &&
                _pendingStatements[^2] is BindStatementNode binding &&
                _pendingStatements[^1] is IfStatementNode &&
                result is ReferenceNode reference && binding.Name == reference.Name;
            if (_pendingStatements.Count != 0 && !safeRootDecomposition)
            {
                var canCaptureValues = _pendingStatements.All(statement =>
                    statement is BindStatementNode
                    {
                        IsMutable: false,
                        Initializer: CallExpressionNode or ExpressionCallNode or TypeOperationNode or TypeOfExpressionNode
                    }) &&
                    !expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(invocation =>
                        _semanticModel?.GetSymbolInfo(invocation).Symbol is IMethodSymbol
                        { ReturnsByRef: true } or IMethodSymbol { ReturnsByRefReadonly: true });
                if (canCaptureValues)
                {
                    foreach (var captured in _pendingStatements.Cast<BindStatementNode>().Reverse())
                    {
                        // A var pattern always matches, including null. It keeps
                        // receiver evaluation inside this operand without a delegate.
                        result = new ConditionalExpressionNode(captured.Span,
                            new IsPatternNode(captured.Span, captured.Initializer!, "var", captured.Name),
                            result, new ThrowExpressionNode(captured.Span,
                                new NewExpressionNode(captured.Span, "System.InvalidOperationException",
                                    [], [new StringLiteralNode(captured.Span, "Unreachable conditional capture")])));
                    }
                }
                else
                {
                    result = PreserveConditionalOperand(expression);
                }
                _pendingStatements.Clear();
            }
            var produced = _pendingStatements.ToList();
            _pendingStatements.Clear();
            _pendingStatements.AddRange(enclosingPending);
            _pendingStatements.AddRange(produced);
            succeeded = true;
            return result;
        }
        finally
        {
            _conditionalRegionDepth = enclosingDepth;
            if (!succeeded)
                _pendingStatements.Clear();
        }
    }

    private static bool IsCompleteStatementValue(ExpressionSyntax expression)
    {
        SyntaxNode root = expression;
        while (root.Parent is ParenthesizedExpressionSyntax parent)
            root = parent;
        return root.Parent is ReturnStatementSyntax ||
            root.Parent is EqualsValueClauseSyntax
            {
                Parent: VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax
                    {
                        Variables.Count: 1,
                        Parent: LocalDeclarationStatementSyntax
                    }
                }
            };
    }

    private ExpressionNode PreserveConditionalOperand(
        ExpressionSyntax expression, string feature = "conditional-expression-hoisting")
        => throw EscalateExpression(expression, feature, preserveMember: true);

    private ExpressionNode ConvertLiteral(LiteralExpressionSyntax literal)
    {
        return literal.Kind() switch
        {
            SyntaxKind.NumericLiteralExpression when literal.Token.Value is int intVal =>
                CreateIntLiteralNode(literal, intVal),
            SyntaxKind.NumericLiteralExpression when literal.Token.Value is double doubleVal =>
                new FloatLiteralNode(GetTextSpan(literal), doubleVal),
            // #774: a `float` literal must not widen to `double` — carry the
            // single-precision width so precision and overload resolution survive.
            SyntaxKind.NumericLiteralExpression when literal.Token.Value is float floatVal =>
                new FloatLiteralNode(GetTextSpan(literal), floatVal) { IsSingle = true },
            SyntaxKind.NumericLiteralExpression when literal.Token.Value is decimal decVal =>
                new DecimalLiteralNode(GetTextSpan(literal), decVal),
            // #774: a `long` literal carries an explicit 64-bit width even when the
            // value fits a smaller type (e.g. `5L`), so it is not narrowed to int.
            SyntaxKind.NumericLiteralExpression when literal.Token.Value is long longVal =>
                CreateIntLiteralNode(literal, longVal, isLong: true),
            // #774: `uint` stays 32-bit unsigned (e.g. `7u`, `4000000000u`) — never
            // silently promoted to a signed long crossing the Calor text boundary.
            SyntaxKind.NumericLiteralExpression when literal.Token.Value is uint uintVal =>
                new IntLiteralNode(GetTextSpan(literal), uintVal,
                    literal.Token.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase),
                    isUnsigned: true, uintVal),
            SyntaxKind.NumericLiteralExpression when literal.Token.Value is ulong ulongVal =>
                new IntLiteralNode(GetTextSpan(literal), unchecked((long)ulongVal),
                    literal.Token.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase),
                    isUnsigned: true, ulongVal) { IsLong = true },
            SyntaxKind.StringLiteralExpression =>
                new StringLiteralNode(GetTextSpan(literal), literal.Token.ValueText),
            SyntaxKind.Utf8StringLiteralExpression =>
                new StringLiteralNode(GetTextSpan(literal), literal.Token.ValueText) { IsUtf8 = true },
            // #774: char literals must keep char semantics — a string literal
            // silently changes comparisons and overload resolution. Calor's
            // native representation is (char-lit "x"), which the C# emitter
            // turns back into a compile-time-constant char literal 'x'.
            SyntaxKind.CharacterLiteralExpression =>
                ConvertCharLiteral(literal),
            SyntaxKind.TrueLiteralExpression =>
                new BoolLiteralNode(GetTextSpan(literal), true),
            SyntaxKind.FalseLiteralExpression =>
                new BoolLiteralNode(GetTextSpan(literal), false),
            SyntaxKind.NullLiteralExpression =>
                new ReferenceNode(GetTextSpan(literal), "null"),
            SyntaxKind.DefaultLiteralExpression =>
                DefaultValue(literal, GetTextSpan(literal)),
            SyntaxKind.ArgListExpression =>
                throw EscalateExpression(literal, "varargs", preserveMember: true),
            _ => CreateFallbackExpression(literal, "unknown-literal")
        };
    }

    /// <summary>
    /// Preserves a C# char value in the existing char-operation AST. Both
    /// emitters write escaped character literals, including lone UTF-16 surrogates.
    /// </summary>
    private ExpressionNode ConvertCharLiteral(LiteralExpressionSyntax literal)
    {
        var value = literal.Token.ValueText;
        _context.RecordFeatureUsage("char-literal");
        return new CharOperationNode(GetTextSpan(literal), CharOp.CharLiteral,
            new List<ExpressionNode>
            {
                new StringLiteralNode(GetTextSpan(literal), value)
            });
    }

    /// <summary>
    /// 0.30: a C# `const int`/`const long` local becomes an ordinary Calor local, so a use of it
    /// is no longer a constant expression. C# converts an int constant to byte, short and the
    /// other narrower types by value, so `G(k)` with `const int k = 1` calls `G(byte)` while
    /// `G(int local)` calls `G(long)`. A use of such a local is written as its value, which
    /// keeps the constant (and the overload) the original had. Only int and long constants have
    /// constant conversions; other const locals keep their name.
    /// </summary>
    private IntLiteralNode? ConstantLocalValue(IdentifierNameSyntax identifier)
    {
        if (_semanticModel == null || identifier.SyntaxTree != _semanticModel.SyntaxTree
            || identifier.Parent is NameColonSyntax or NameEqualsSyntax
            || _semanticModel.GetSymbolInfo(identifier).Symbol is not ILocalSymbol
            {
                IsConst: true, HasConstantValue: true, Type.SpecialType: SpecialType.System_Int32 or SpecialType.System_Int64
            } local)
            return null;
        return local.ConstantValue switch
        {
            int value => new IntLiteralNode(GetTextSpan(identifier), value),
            long value => new IntLiteralNode(GetTextSpan(identifier), value) { IsLong = true },
            _ => null
        };
    }

    private IntLiteralNode CreateIntLiteralNode(LiteralExpressionSyntax literal, long value, bool isLong = false)
    {
        var isHex = literal.Token.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (isHex)
            return new IntLiteralNode(GetTextSpan(literal), value, isHex: true, isUnsigned: false, (ulong)value) { IsLong = isLong };
        return new IntLiteralNode(GetTextSpan(literal), value) { IsLong = isLong };
    }

    private ExpressionNode ConvertBinaryExpression(BinaryExpressionSyntax binary)
    {
        if (binary.IsKind(SyntaxKind.AsExpression))
        {
            _context.RecordFeatureUsage("as");
            var left = ConvertExpression(binary.Left);
            // Convert block-level collections to inline for as/is operands
            if (IsBlockLevelCollection(left))
                left = ConvertBlockLevelCollectionToNew(left, ExtractTypeHint(binary.Left), allowInline: false);
            var typeName = TypeMapper.CSharpToCalor(binary.Right.ToString());
            return new TypeOperationNode(GetTextSpan(binary), TypeOp.As, left, typeName);
        }
        if (binary.IsKind(SyntaxKind.IsExpression))
        {
            _context.RecordFeatureUsage("is");
            var left = ConvertExpression(binary.Left);
            var typeName = TypeMapper.CSharpToCalor(binary.Right.ToString());
            return new TypeOperationNode(GetTextSpan(binary), TypeOp.Is, left, typeName);
        }

        // Keep exception construction inside the conditional operand.
        if (binary.IsKind(SyntaxKind.CoalesceExpression) && binary.Right is ThrowExpressionSyntax throwExpr)
        {
            _context.RecordFeatureUsage("null-coalescing-throw");
            _context.IncrementConverted();
            return new NullCoalesceNode(GetTextSpan(binary),
                ConvertExpression(binary.Left), ConvertThrowExpression(throwExpr));
        }

        // Handle null-coalescing operator: x ?? y → (?? x y)
        if (binary.IsKind(SyntaxKind.CoalesceExpression))
        {
            _context.RecordFeatureUsage("null-coalescing");
            var left = ConvertExpression(binary.Left);
            var right = ConvertExpression(binary.Right);

            // 0.30: native syntax writes `value?.Length ?? 0` inline, as it already does for a
            // longer chain (`value?.Length.ToString() ?? x`). The retired Lisp form needed a
            // temp here, and that hoist inside this conditional region preserved the member.
            return new NullCoalesceNode(GetTextSpan(binary), left, right);
        }

        var op = binary.OperatorToken.Text;
        // #774: an unknown operator must never silently become addition —
        // escalate the containing member to §CSHARP interop instead.
        var binaryOp = BinaryOperatorExtensions.FromString(op)
            ?? throw EscalateExpression(binary, "unsupported-binary-operator");
        // Eager updates need statement preludes, not a retired unary expression. The
        // ordered conversion still refuses to move them before an observable operand.
        var hasUpdate = ContainsUpdateExpression(binary);
        var operands = ConvertOrderedExpressions([binary.Left, binary.Right], inPlace: !hasUpdate,
            captureBeforeUpdates: hasUpdate && _conditionalRegionDepth == 0 && HasStatementTemporaryContext(binary));

        return new BinaryOperationNode(GetTextSpan(binary), binaryOp, operands[0], operands[1]);
    }

    private ExpressionNode ConvertIsPatternExpression(IsPatternExpressionSyntax isPattern)
    {
        if (isPattern.Pattern.DescendantNodesAndSelf().Any(pattern =>
                pattern is VarPatternSyntax { Designation: ParenthesizedVariableDesignationSyntax }
                or RecursivePatternSyntax { PositionalPatternClause: not null }
                or RecursivePatternSyntax { PropertyPatternClause.Subpatterns.Count: > 0 }
                or RecursivePatternSyntax { Designation: not null }))
            throw EscalateExpression(isPattern, "complex-is-pattern");

        var subjectType = _semanticModel?.GetTypeInfo(isPattern.Expression).Type;
        for (var type = subjectType as INamedTypeSymbol; type != null; type = type.BaseType)
        {
            // Metadata string equality preserves constant-pattern value and null semantics.
            if (type.SpecialType == SpecialType.System_String && type.Locations.Any(location => location.IsInMetadata))
                continue;
            if (type.GetMembers("op_Equality").Length > 0 || type.GetMembers("op_Inequality").Length > 0)
                throw EscalateExpression(isPattern, "complex-is-pattern");
        }
        if (subjectType?.TypeKind == TypeKind.Dynamic
            || isPattern.Pattern.DescendantNodesAndSelf().Any(pattern => pattern is BinaryPatternSyntax)
                && (_semanticModel == null || !IsFixedValue(isPattern.Expression, [])))
            throw EscalateExpression(isPattern, "complex-is-pattern");

        // Convert "x is null" to "(== x null)"
        // Convert "x is not null" to "(!= x null)"
        var left = ConvertExpression(isPattern.Expression);

        return isPattern.Pattern switch
        {
            // `x is IDisposable` / `x is not IDisposable`: a bare name in pattern position parses
            // as a constant pattern even when it binds to a type. It is a type test, never `==`.
            ConstantPatternSyntax constant when ConstantPatternDenotesType(constant) =>
                new TypeOperationNode(GetTextSpan(isPattern), TypeOp.Is, left,
                    TypeMapper.CSharpToCalor(constant.Expression.ToString())),
            UnaryPatternSyntax { OperatorToken.Text: "not", Pattern: ConstantPatternSyntax notTypeName }
                when ConstantPatternDenotesType(notTypeName) =>
                new UnaryOperationNode(GetTextSpan(isPattern), UnaryOperator.Not,
                    new TypeOperationNode(GetTextSpan(isPattern), TypeOp.Is, left,
                        TypeMapper.CSharpToCalor(notTypeName.Expression.ToString()))),
            ConstantPatternSyntax constant =>
                // "x is null" or "x is value"
                new BinaryOperationNode(
                    GetTextSpan(isPattern),
                    BinaryOperator.Equal,
                    left,
                    ConstantPatternValue(constant)),
            UnaryPatternSyntax { OperatorToken.Text: "not", Pattern: ConstantPatternSyntax notConstant } =>
                // "x is not null" or "x is not value"
                new BinaryOperationNode(
                    GetTextSpan(isPattern),
                    BinaryOperator.NotEqual,
                    left,
                    ConstantPatternValue(notConstant)),
            TypePatternSyntax typePattern =>
                // "x is SomeType" - convert to type operation
                new TypeOperationNode(GetTextSpan(isPattern), TypeOp.Is, left,
                    TypeMapper.CSharpToCalor(typePattern.Type.ToString())),
            UnaryPatternSyntax { OperatorToken.Text: "not", Pattern: TypePatternSyntax notType } =>
                // "x is not SomeType" - negate type check
                new UnaryOperationNode(GetTextSpan(isPattern), UnaryOperator.Not,
                    new TypeOperationNode(GetTextSpan(isPattern), TypeOp.Is, left,
                        TypeMapper.CSharpToCalor(notType.Type.ToString()))),
            DeclarationPatternSyntax declPattern =>
                ConvertDeclarationPattern(isPattern, left, declPattern),
            RelationalPatternSyntax relPattern =>
                // "x is > 5" → "(> x 5)"
                ConvertPatternToExpression(relPattern, left),
            BinaryPatternSyntax binaryPattern =>
                // "x is > 5 or < 3" → "(|| (> x 5) (< x 3))"
                ConvertPatternToExpression(binaryPattern, left),
            UnaryPatternSyntax { OperatorToken.Text: "not", Pattern: DeclarationPatternSyntax notDecl } =>
                // "x is not SomeType name" → negate the type check with variable hoisting
                new UnaryOperationNode(GetTextSpan(isPattern), UnaryOperator.Not,
                    ConvertDeclarationPattern(isPattern, left, notDecl)),
            UnaryPatternSyntax { OperatorToken.Text: "not", Pattern: RecursivePatternSyntax notRecursive } =>
                // "x is not { Prop: val }" → negate the recursive pattern check
                new UnaryOperationNode(GetTextSpan(isPattern), UnaryOperator.Not,
                    ConvertRecursiveIsPattern(isPattern, left, notRecursive)),
            UnaryPatternSyntax { OperatorToken.Text: "not" } unaryPattern =>
                // "x is not > 5" → "(! (> x 5))"
                ConvertPatternToExpression(unaryPattern, left),
            RecursivePatternSyntax recursivePattern =>
                ConvertRecursiveIsPattern(isPattern, left, recursivePattern),
            VarPatternSyntax varPattern =>
                ConvertVarIsPattern(isPattern, left, varPattern),
            ListPatternSyntax listPat =>
                ConvertListPatternIsExpression(isPattern, left, listPat),
            ParenthesizedPatternSyntax parens =>
                ConvertIsPatternExpression(isPattern.WithPattern(parens.Pattern)),
            _ =>
                // For other patterns, create a fallback expression
                CreateFallbackExpression(isPattern, "complex-is-pattern")
        };
    }

    /// <summary>
    /// Converts a pattern used in an <c>is</c> expression into an equivalent boolean expression.
    /// For example, <c>x is > 5 or < 3</c> becomes <c>(|| (> x 5) (< x 3))</c>.
    /// </summary>
    private ExpressionNode ConvertPatternToExpression(PatternSyntax pattern, ExpressionNode subject)
    {
        return pattern switch
        {
            // #774: relational/binary pattern operators use exhaustive mappings —
            // an unknown operator escalates instead of silently becoming ==/&&.
            RelationalPatternSyntax relPattern =>
                new BinaryOperationNode(
                    GetTextSpan(relPattern),
                    relPattern.OperatorToken.Kind() switch
                    {
                        SyntaxKind.LessThanToken => BinaryOperator.LessThan,
                        SyntaxKind.LessThanEqualsToken => BinaryOperator.LessOrEqual,
                        SyntaxKind.GreaterThanToken => BinaryOperator.GreaterThan,
                        SyntaxKind.GreaterThanEqualsToken => BinaryOperator.GreaterOrEqual,
                        _ => throw EscalateExpression(relPattern, "unsupported-pattern-operator")
                    },
                    subject,
                    ConvertExpression(relPattern.Expression)),
            BinaryPatternSyntax binaryPattern =>
                new BinaryOperationNode(
                    GetTextSpan(binaryPattern),
                    binaryPattern.OperatorToken.Kind() switch
                    {
                        SyntaxKind.OrKeyword => BinaryOperator.Or,
                        SyntaxKind.AndKeyword => BinaryOperator.And,
                        _ => throw EscalateExpression(binaryPattern, "unsupported-pattern-operator")
                    },
                    ConvertPatternToExpression(binaryPattern.Left, subject),
                    ConvertPatternToExpression(binaryPattern.Right, subject)),
            UnaryPatternSyntax { OperatorToken.Text: "not" } unaryPattern =>
                new UnaryOperationNode(
                    GetTextSpan(unaryPattern),
                    UnaryOperator.Not,
                    ConvertPatternToExpression(unaryPattern.Pattern, subject)),
            ConstantPatternSyntax constant =>
                new BinaryOperationNode(
                    GetTextSpan(constant),
                    BinaryOperator.Equal,
                    subject,
                    ConstantPatternValue(constant)),
            ParenthesizedPatternSyntax parenPattern =>
                ConvertPatternToExpression(parenPattern.Pattern, subject),
            TypePatternSyntax typePattern =>
                new TypeOperationNode(GetTextSpan(typePattern), TypeOp.Is, subject,
                    TypeMapper.CSharpToCalor(typePattern.Type.ToString())),
            DeclarationPatternSyntax declPattern =>
                new TypeOperationNode(GetTextSpan(declPattern), TypeOp.Is, subject,
                    TypeMapper.CSharpToCalor(declPattern.Type.ToString())),
            RecursivePatternSyntax recursivePattern =>
                ConvertRecursivePatternToExpression(recursivePattern, subject),
            VarPatternSyntax varPattern =>
                ConvertVarPatternToExpression(varPattern, subject),
            ListPatternSyntax listPat =>
                ConvertListPatternToMatchExpression(listPat, subject),
            _ =>
                CreateFallbackExpression(pattern, "complex-is-pattern")
        };
    }

    /// <summary>
    /// Converts a var pattern (always matches) to a boolean expression with variable hoisting.
    /// </summary>
    private ExpressionNode ConvertVarPatternToExpression(VarPatternSyntax varPattern, ExpressionNode subject)
    {
        var span = GetTextSpan(varPattern);
        switch (varPattern.Designation)
        {
            case SingleVariableDesignationSyntax singleVar:
                _pendingStatements.Add(new BindStatementNode(
                    span, singleVar.Identifier.Text, "object", isMutable: false, subject, new AttributeCollection()));
                return new BoolLiteralNode(span, true);

            case ParenthesizedVariableDesignationSyntax parenVar:
                for (var i = 0; i < parenVar.Variables.Count; i++)
                {
                    if (parenVar.Variables[i] is SingleVariableDesignationSyntax sv)
                    {
                        var itemAccess = new FieldAccessNode(span, subject, $"Item{i + 1}");
                        _pendingStatements.Add(new BindStatementNode(
                            span, sv.Identifier.Text, "object", isMutable: false, itemAccess, new AttributeCollection()));
                    }
                }
                return new BoolLiteralNode(span, true);

            default:
                return new BoolLiteralNode(span, true);
        }
    }

    /// <summary>
    /// Converts a RecursivePatternSyntax inside a binary/compound pattern context
    /// to a boolean expression (type check + property checks).
    /// </summary>
    private ExpressionNode ConvertRecursivePatternToExpression(
        RecursivePatternSyntax pattern, ExpressionNode subject)
    {
        var span = GetTextSpan(pattern);

        ExpressionNode result;
        if (pattern.Type != null)
        {
            result = new TypeOperationNode(span, TypeOp.Is, subject,
                TypeMapper.CSharpToCalor(pattern.Type.ToString()));
        }
        else
        {
            result = new BinaryOperationNode(span, BinaryOperator.NotEqual, subject,
                new ReferenceNode(span, "null"));
        }

        if (pattern.PropertyPatternClause != null)
        {
            foreach (var subpattern in pattern.PropertyPatternClause.Subpatterns)
            {
                if (subpattern.NameColon != null)
                {
                    var propName = subpattern.NameColon.Name.Identifier.Text;
                    var propAccess = new FieldAccessNode(GetTextSpan(subpattern), subject, propName);
                    var propCheck = ConvertSubpatternToExpression(subpattern.Pattern, propAccess);
                    result = new BinaryOperationNode(span, BinaryOperator.And, result, propCheck);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Converts `out var x` or `out Type x` declaration expressions.
    /// Hoists a variable declaration via _pendingStatements, returns a reference to the variable.
    /// </summary>
    private ExpressionNode ConvertDeclarationExpression(DeclarationExpressionSyntax declExpr)
    {
        _context.RecordFeatureUsage("out-var");

        // #943 (D1 RO-DECL-1): only a lowered declaration converts; any other out declaration
        // (loop or using header, lambda, query, expression body, initializer) is preserved.
        if (_loweredOutDeclarations.Contains(declExpr) && declExpr.Designation is SingleVariableDesignationSyntax lowered)
            return new ReferenceNode(GetTextSpan(declExpr), lowered.Identifier.ValueText, isVerbatim: true);
        if (declExpr.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not (int)SyntaxKind.None }
            && declExpr.Designation is SingleVariableDesignationSyntax)
            throw EscalateExpression(declExpr, "out-var");

        if (_conditionalRegionDepth > 0)
            return PreserveConditionalOperand(declExpr);

        if (declExpr.Designation is SingleVariableDesignationSyntax singleVar)
        {
            var varName = singleVar.Identifier.Text;
            var typeName = declExpr.Type.IsVar
                ? (string?)null
                : TypeMapper.CSharpToCalor(declExpr.Type.ToString());

            // Hoist a variable declaration: §B{varName:Type} default
            _pendingStatements.Add(new BindStatementNode(
                GetTextSpan(declExpr),
                varName,
                typeName,
                isMutable: true,
                initializer: null,
                new AttributeCollection()));

            return new ReferenceNode(GetTextSpan(declExpr), varName, isVerbatim: true);
        }

        // Discard pattern: `out _`
        if (declExpr.Designation is DiscardDesignationSyntax)
        {
            return new ReferenceNode(GetTextSpan(declExpr), "_");
        }

        // Parenthesized variable designation: var (a, b) in expression context
        if (declExpr.Designation is ParenthesizedVariableDesignationSyntax parenVar)
        {
            _context.RecordFeatureUsage("tuple-deconstruction");
            // Hoist individual variable declarations
            foreach (var variable in parenVar.Variables)
            {
                if (variable is SingleVariableDesignationSyntax sv)
                {
                    _pendingStatements.Add(new BindStatementNode(
                        GetTextSpan(declExpr),
                        sv.Identifier.Text,
                        null,
                        isMutable: true,
                        initializer: null,
                        new AttributeCollection()));
                }
            }
            // Return a reference to the first variable as the expression value
            var firstName = parenVar.Variables.OfType<SingleVariableDesignationSyntax>().FirstOrDefault()?.Identifier.Text ?? "_";
            return new ReferenceNode(GetTextSpan(declExpr), firstName, isVerbatim: true);
        }

        return CreateFallbackExpression(declExpr, "complex-declaration");
    }

    /// <summary>
    /// #943 (D1 RO-DECL-1, RO-DECL-2, RO-NULL-4, RO-UNS-1): for a statement directly in a block,
    /// returns a mutable binding for each `out var x` / `out T x` in an expression statement, local
    /// declaration, return, or `if` condition (outside lambdas and queries), placed before the
    /// statement. Escalates the statement to C# when a declaration's type is not expressible or
    /// its name is visible or declared elsewhere in its scope, when a `_` operand binds to a
    /// declared symbol, or when an out/in argument targets a method type parameter.
    /// </summary>
    private List<StatementNode> LowerOutDeclarations(StatementSyntax statement)
    {
        var result = new List<StatementNode>();
        if (_semanticModel == null || statement.SyntaxTree != _semanticModel.SyntaxTree)
            return result;
        // RO-DECL-1 never lowers in a lambda; its out declarations stay C# (ConvertDeclarationExpression).
        var inLambda = statement.Ancestors().Any(node => node is AnonymousFunctionExpressionSyntax);
        foreach (var argument in statement.DescendantNodes().OfType<ArgumentSyntax>()
                     .Where(argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None)))
        {
            if (argument.Expression is IdentifierNameSyntax { Identifier.ValueText: "_" } discard
                && _semanticModel.GetSymbolInfo(discard).Symbol is not (null or IDiscardSymbol))
                throw EscalateExpression(statement, "out-var");
            if (argument.Parent?.Parent is ExpressionSyntax call
                && _semanticModel.GetSymbolInfo(call).Symbol is IMethodSymbol method
                && DetermineParameter(argument, method) is { } parameter
                && parameter.OriginalDefinition.Type is ITypeParameterSymbol
                    { TypeParameterKind: TypeParameterKind.Method }
                && parameter.RefKind != RefKind.Ref)
                throw EscalateExpression(statement, argument.RefKindKeyword.ValueText + "-parameter");
        }
        SyntaxNode? scanned = inLambda ? null : statement switch
        {
            ExpressionStatementSyntax or LocalDeclarationStatementSyntax or ReturnStatementSyntax => statement,
            IfStatementSyntax ifStatement => ifStatement.Condition,
            _ => null
        };
        if (scanned == null)
            return result;
        var declarations = scanned.DescendantNodesAndSelf(node =>
                node is not (AnonymousFunctionExpressionSyntax or QueryExpressionSyntax))
            .OfType<DeclarationExpressionSyntax>()
            .Where(declaration => declaration.Parent is ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.OutKeyword }
                && declaration.Designation is SingleVariableDesignationSyntax);
        foreach (var declaration in declarations)
        {
            var designation = (SingleVariableDesignationSyntax)declaration.Designation;
            var name = designation.Identifier.ValueText;
            var local = _semanticModel.GetDeclaredSymbol(designation) as ILocalSymbol;
            var type = local?.Type;
            // The local shadows same-named members in a lookup at the statement, so members are
            // looked up from the enclosing type declaration as well.
            var collides = local == null
                || _semanticModel.LookupSymbols(statement.SpanStart, name: name)
                    .Any(symbol => !SymbolEqualityComparer.Default.Equals(symbol, local))
                || statement.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } container
                    && _semanticModel.LookupSymbols(container.OpenBraceToken.Span.End, name: name).Length > 0
                || statement.Parent!.DescendantNodes().Any(node => node != designation && DeclaresName(node, name));
            // An interpolation hole is converted from its text, so the declaration cannot move out of it.
            // An explicit `out T x` names its type; `out var x` needs a type the semantic model knows.
            var unknownType = declaration.Type.IsVar && (type is null or { TypeKind: TypeKind.Error or TypeKind.Dynamic }
                or { IsAnonymousType: true } || !type.CanBeReferencedByName && type is not IArrayTypeSymbol);
            if (collides || unknownType || type is { IsRefLikeType: true }
                || declaration.Ancestors().Any(node => node is InterpolationSyntax)
                // A chained assignment (`x = y = F(out var n)`) stays C#: the #1574 single-evaluation
                // lowering is not certified together with a lowered out declaration.
                || scanned.DescendantNodes().Any(node => node is AssignmentExpressionSyntax { Parent: not ExpressionStatementSyntax })
                || DefaultNameCollides(statement)) // `default` would read it (#1573: also a private base member)
                throw EscalateExpression(statement, "out-var");
            _loweredOutDeclarations.Add(declaration);
            var typeName = declaration.Type.IsVar
                ? TypeMapper.CSharpToCalor(type!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat
                    .WithMiscellaneousOptions(SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
                        | SymbolDisplayMiscellaneousOptions.ExpandNullable
                        | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier)))
                : TypeMapper.CSharpToCalor(declaration.Type.ToString());
            // `default`, as for `int x;`: a bare binding would take a next-line `§C` as its initializer.
            // Native `default(T)` takes only a built-in type, so another reference type (`out var
            // int[] n`) starts as `null`, as a reference local does.
            var initial = type is { IsReferenceType: true, TypeKind: not (TypeKind.Error or TypeKind.Dynamic),
                SpecialType: not (SpecialType.System_String or SpecialType.System_Object) }
                ? "null" : "default";
            result.Add(new BindStatementNode(GetTextSpan(declaration), name, typeName, isMutable: true,
                new ReferenceNode(GetTextSpan(declaration), initial), new AttributeCollection()));
        }
        return result;
    }

    private static bool IsByReferenceParameter(ParameterSyntax parameter)
        => FeatureSupport.IsByReferenceParameter(parameter);

    // RO-NULL-3: flow attributes such as [NotNullWhen] stay inert metadata on a native declaration;
    // callers that type-check only through them are refused by the nullability checks.
    private static bool IsUnsupportedByReferenceParameter(ParameterSyntax parameter)
    {
        if (!IsByReferenceParameter(parameter))
            return false;
        var typeName = parameter.Type?.ToString();
        var methodTypeParameters = (parameter.Parent?.Parent as MethodDeclarationSyntax)?.TypeParameterList?.Parameters;
        return parameter.Modifiers.Any(modifier => modifier.Kind() is SyntaxKind.ScopedKeyword or SyntaxKind.ReadOnlyKeyword or SyntaxKind.ThisKeyword)
            || parameter.Parent?.Parent is DelegateDeclarationSyntax
            || methodTypeParameters?.Any(typeParameter => typeParameter.Identifier.ValueText == typeName?.TrimEnd('?')) == true
                && (!parameter.Modifiers.Any(SyntaxKind.RefKeyword) || parameter.Type is not IdentifierNameSyntax);
    }

    private static IParameterSymbol? DetermineParameter(ArgumentSyntax argument, IMethodSymbol method)
    {
        if (argument.NameColon is { } nameColon)
            return method.Parameters.FirstOrDefault(parameter => parameter.Name == nameColon.Name.Identifier.ValueText);
        var index = ((BaseArgumentListSyntax)argument.Parent!).Arguments.IndexOf(argument);
        return index >= 0 && index < method.Parameters.Length ? method.Parameters[index] : null;
    }

    private static bool DeclaresName(SyntaxNode node, string name) => node switch
    {
        VariableDeclaratorSyntax declarator => declarator.Identifier.ValueText == name,
        SingleVariableDesignationSyntax designation => designation.Identifier.ValueText == name,
        ParameterSyntax parameter => parameter.Identifier.ValueText == name,
        ForEachStatementSyntax forEach => forEach.Identifier.ValueText == name,
        CatchDeclarationSyntax catchDeclaration => catchDeclaration.Identifier.ValueText == name,
        LocalFunctionStatementSyntax localFunction => localFunction.Identifier.ValueText == name,
        _ => false
    };

    /// <summary>
    /// Keeps declaration-pattern binding inside the successful type test.
    /// </summary>
    private ExpressionNode ConvertDeclarationPattern(
        IsPatternExpressionSyntax isPattern,
        ExpressionNode left,
        DeclarationPatternSyntax declPattern)
    {
        var calorType = TypeMapper.CSharpToCalor(declPattern.Type.ToString());

        if (declPattern.Designation is SingleVariableDesignationSyntax conditionalVariable)
            return new IsPatternNode(GetTextSpan(isPattern), left, calorType,
                conditionalVariable.Identifier.ValueText);

        // Return the type check as the expression
        return new TypeOperationNode(GetTextSpan(isPattern), TypeOp.Is, left, calorType);
    }

    /// <summary>
    /// Converts <c>x is var name</c> or <c>x is var (a, b)</c> patterns.
    /// var patterns always match; they just bind the value to a variable.
    /// </summary>
    private ExpressionNode ConvertVarIsPattern(
        IsPatternExpressionSyntax isPattern,
        ExpressionNode left,
        VarPatternSyntax varPattern)
    {
        var span = GetTextSpan(isPattern);

        switch (varPattern.Designation)
        {
            case SingleVariableDesignationSyntax singleVar:
            {
                // "x is var name" → hoist binding, return true (always matches)
                if (_semanticModel?.GetDeclaredSymbol(singleVar) is not ILocalSymbol variable)
                    throw EscalateExpression(isPattern, "complex-is-pattern");
                var varName = singleVar.Identifier.Text;
                _pendingStatements.Add(new BindStatementNode(
                    span, varName, TypeMapper.CSharpToCalor(variable.Type.ToDisplayString()),
                    isMutable: false, left, new AttributeCollection()));
                return new BoolLiteralNode(span, true);
            }

            case ParenthesizedVariableDesignationSyntax parenVar:
            {
                // "x is var (a, b)" → tuple deconstruction
                // Hoist each variable, return true
                for (var i = 0; i < parenVar.Variables.Count; i++)
                {
                    if (parenVar.Variables[i] is SingleVariableDesignationSyntax sv)
                    {
                        var varName = sv.Identifier.Text;
                        // Access tuple member via Item1, Item2, etc.
                        var itemAccess = new FieldAccessNode(span, left, $"Item{i + 1}");
                        _pendingStatements.Add(new BindStatementNode(
                            span, varName, "object", isMutable: false, itemAccess, new AttributeCollection()));
                    }
                }
                return new BoolLiteralNode(span, true);
            }

            default:
                return CreateFallbackExpression(isPattern, "complex-is-pattern");
        }
    }

    /// <summary>
    /// Converts <c>x is { Prop: val } name</c> (recursive pattern in is-expression context)
    /// into equivalent boolean expressions with optional variable hoisting.
    /// </summary>
    private ExpressionNode ConvertRecursiveIsPattern(
        IsPatternExpressionSyntax isPattern,
        ExpressionNode left,
        RecursivePatternSyntax recursivePattern)
    {
        var span = GetTextSpan(isPattern);
        _context.RecordFeatureUsage("complex-is-pattern");

        // Determine the type name (if any)
        var typeName = recursivePattern.Type?.ToString();

        // Start with a type check or null check
        ExpressionNode result;
        if (typeName != null)
        {
            var calorType = TypeMapper.CSharpToCalor(typeName);
            result = new TypeOperationNode(span, TypeOp.Is, left, calorType);
        }
        else
        {
            // "x is { }" is a null check → x != null
            result = new BinaryOperationNode(span, BinaryOperator.NotEqual, left,
                new ReferenceNode(span, "null"));
        }

        // If there's a designation, hoist the variable binding
        ExpressionNode subject = left;
        if (recursivePattern.Designation is SingleVariableDesignationSyntax singleVar)
        {
            var varName = singleVar.Identifier.Text;
            var varType = typeName != null ? TypeMapper.CSharpToCalor(typeName) : "object";
            var castExpr = typeName != null
                ? new TypeOperationNode(span, TypeOp.Cast, left, varType)
                : left;
            _pendingStatements.Add(new BindStatementNode(
                span, varName, varType, isMutable: false, castExpr, new AttributeCollection()));
            subject = new ReferenceNode(span, varName, isVerbatim: true);
        }

        // Add property checks: x is { Prop: val } → (x != null) && (x.Prop == val)
        if (recursivePattern.PropertyPatternClause != null)
        {
            foreach (var subpattern in recursivePattern.PropertyPatternClause.Subpatterns)
            {
                if (subpattern.NameColon != null)
                {
                    var propName = subpattern.NameColon.Name.Identifier.Text;
                    var propAccess = new FieldAccessNode(GetTextSpan(subpattern), subject, propName);
                    var propCheck = ConvertSubpatternToExpression(subpattern.Pattern, propAccess);
                    result = new BinaryOperationNode(span, BinaryOperator.And, result, propCheck);
                }
            }
        }

        // Handle positional patterns: x is (a, b) → type check + deconstruction
        if (recursivePattern.PositionalPatternClause != null && typeName != null)
        {
            // For positional patterns in is-expressions, keep the type check
            // and add a TODO for the deconstruction (complex to inline)
            var calorType = TypeMapper.CSharpToCalor(typeName);
            foreach (var (sp, i) in recursivePattern.PositionalPatternClause.Subpatterns.Select((s, i) => (s, i)))
            {
                if (sp.Pattern is DeclarationPatternSyntax decl &&
                    decl.Designation is SingleVariableDesignationSyntax posVar)
                {
                    // Hoist positional variable
                    var posVarName = posVar.Identifier.Text;
                    _pendingStatements.Add(new BindStatementNode(
                        span, posVarName, TypeMapper.CSharpToCalor(decl.Type.ToString()),
                        isMutable: false,
                        new ReferenceNode(span, $"/* positional[{i}] */"),
                        new AttributeCollection()));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Converts a subpattern in a property pattern to a boolean expression.
    /// </summary>
    private ExpressionNode ConvertSubpatternToExpression(PatternSyntax pattern, ExpressionNode subject)
    {
        var span = GetTextSpan(pattern);
        return pattern switch
        {
            ConstantPatternSyntax constant =>
                new BinaryOperationNode(span, BinaryOperator.Equal, subject,
                    ConstantPatternValue(constant)),
            RelationalPatternSyntax rel =>
                ConvertPatternToExpression(rel, subject),
            BinaryPatternSyntax binary =>
                ConvertPatternToExpression(binary, subject),
            UnaryPatternSyntax { OperatorToken.Text: "not" } unary =>
                new UnaryOperationNode(span, UnaryOperator.Not,
                    ConvertSubpatternToExpression(unary.Pattern, subject)),
            TypePatternSyntax typePattern =>
                new TypeOperationNode(span, TypeOp.Is, subject,
                    TypeMapper.CSharpToCalor(typePattern.Type.ToString())),
            DeclarationPatternSyntax declPattern =>
                new TypeOperationNode(span, TypeOp.Is, subject,
                    TypeMapper.CSharpToCalor(declPattern.Type.ToString())),
            RecursivePatternSyntax recursive =>
                ConvertRecursiveSubpatternToExpression(recursive, subject),
            VarPatternSyntax =>
                // var pattern always matches (just binds) → true
                new BoolLiteralNode(span, true),
            DiscardPatternSyntax =>
                // discard always matches → true
                new BoolLiteralNode(span, true),
            ListPatternSyntax listPat =>
                ConvertListPatternToMatchExpression(listPat, subject),
            ParenthesizedPatternSyntax parenPattern =>
                ConvertSubpatternToExpression(parenPattern.Pattern, subject),
            _ => CreateFallbackExpression(pattern, "complex-is-pattern")
        };
    }

    /// <summary>
    /// Handles nested recursive patterns within property checks.
    /// </summary>
    private ExpressionNode ConvertRecursiveSubpatternToExpression(
        RecursivePatternSyntax pattern, ExpressionNode subject)
    {
        var span = GetTextSpan(pattern);
        ExpressionNode result;

        if (pattern.Type != null)
        {
            result = new TypeOperationNode(span, TypeOp.Is, subject,
                TypeMapper.CSharpToCalor(pattern.Type.ToString()));
        }
        else
        {
            result = new BinaryOperationNode(span, BinaryOperator.NotEqual, subject,
                new ReferenceNode(span, "null"));
        }

        if (pattern.PropertyPatternClause != null)
        {
            foreach (var subpattern in pattern.PropertyPatternClause.Subpatterns)
            {
                if (subpattern.NameColon != null)
                {
                    var propName = subpattern.NameColon.Name.Identifier.Text;
                    var propAccess = new FieldAccessNode(GetTextSpan(subpattern), subject, propName);
                    var propCheck = ConvertSubpatternToExpression(subpattern.Pattern, propAccess);
                    result = new BinaryOperationNode(span, BinaryOperator.And, result, propCheck);
                }
            }
        }

        return result;
    }

    private ExpressionNode ConvertCollectionExpression(CollectionExpressionSyntax collection)
    {
        if (collection.Elements.Any(element => element is WithElementSyntax))
            throw EscalateExpression(collection, "collection-expression-arguments");
        if (ContainsInitializerCreation(collection))
            return PreserveInitializerContainer(collection, "collection-expression");
        if (_semanticModel?.GetTypeInfo(collection).ConvertedType is not IArrayTypeSymbol
            || collection.Elements.OfType<SpreadElementSyntax>().Any(spread =>
                collection.Elements.Count != 1
                || _semanticModel.GetTypeInfo(spread.Expression).Type is not IArrayTypeSymbol))
            throw EscalateExpression(collection, "collection-expression");
        // Convert C# 12 collection expressions: [] or [1, 2, 3]
        // Empty collection: use Array.Empty<T>() for inline compatibility
        // (block-level §LIST with 0 elements causes issues in expression contexts like switch arms)
        if (collection.Elements.Count == 0)
        {
            // Try to infer element type from semantic model
            var elemType = "object";
            if (_semanticModel != null)
            {
                var typeInfo = _semanticModel.GetTypeInfo(collection);
                if (typeInfo.ConvertedType is IArrayTypeSymbol arrayType)
                    elemType = TypeMapper.CSharpToCalor(arrayType.ElementType.ToDisplayString());
                else if (typeInfo.ConvertedType is INamedTypeSymbol namedType && namedType.TypeArguments.Length > 0)
                    elemType = TypeMapper.CSharpToCalor(namedType.TypeArguments[0].ToDisplayString());
            }
            // Emit as Array.Empty<T>() — a simple inline call expression
            return new CallExpressionNode(
                GetTextSpan(collection),
                $"Array.Empty<{elemType}>",
                new List<ExpressionNode>(),
                new List<string>());
        }

        // Convert collection expression to ArrayCreationNode
        // This allows proper round-tripping through Calor
        var id = _context.GenerateId("arr");
        var name = _context.GenerateId("arr");

        var initializer = new List<ExpressionNode>();
        string? elementType = null;

        foreach (var element in collection.Elements)
        {
            if (element is ExpressionElementSyntax exprElement)
            {
                var converted = ConvertArrayElement(exprElement.Expression);
                initializer.Add(converted);

                // Try to infer element type from first element
                if (elementType == null)
                {
                    elementType = InferTypeFromExpression(exprElement.Expression);
                }
            }
            else if (element is SpreadElementSyntax spread)
            {
                // Spread-only collection [..expr] → convert to expr.ToList()
                if (collection.Elements.Count == 1)
                {
                    _context.RecordFeatureUsage("collection-spread");
                    return new CallExpressionNode(GetTextSpan(collection), "System.Linq.Enumerable.ToArray",
                        [ConvertInPlace(spread.Expression, always: true)]);
                }
                // Mixed spread [..a, ..b] or [1, ..a] — convert to Concat chain
                _context.RecordFeatureUsage("collection-spread");
                return ConvertMixedSpreadCollection(collection);
            }
        }

        // Default to "any" if we can't infer the type
        elementType ??= "any";

        return new ArrayCreationNode(
            GetTextSpan(collection),
            id,
            name,
            elementType,
            null, // no explicit size
            initializer,
            new AttributeCollection());
    }

    /// <summary>
    /// Converts a mixed spread collection expression like [..a, ..b] or [1, ..a]
    /// to a Concat chain: a.Concat(b).ToList() or new[] { 1 }.Concat(a).ToList()
    /// </summary>
    private ExpressionNode ConvertMixedSpreadCollection(CollectionExpressionSyntax collection)
    {
        var span = GetTextSpan(collection);

        // Group consecutive non-spread elements into arrays, keep spreads as-is
        // Build a list of "chunks" — each is either a spread reference or an array of literals
        var chunks = new List<ExpressionNode>();
        var currentItems = new List<ExpressionNode>();

        foreach (var element in collection.Elements)
        {
            if (element is SpreadElementSyntax spread)
            {
                // Flush accumulated non-spread items as an array
                if (currentItems.Count > 0)
                {
                    var arrId = _context.GenerateId("arr");
                    var elementType = InferElementType(currentItems);
                    chunks.Add(new ArrayCreationNode(span, arrId, arrId, elementType, null,
                        new List<ExpressionNode>(currentItems), new AttributeCollection()));
                    currentItems.Clear();
                }
                chunks.Add(ConvertExpression(spread.Expression));
            }
            else if (element is ExpressionElementSyntax exprElement)
            {
                currentItems.Add(ConvertExpression(exprElement.Expression));
            }
        }

        // Flush any remaining items
        if (currentItems.Count > 0)
        {
            var arrId = _context.GenerateId("arr");
            var elementType = InferElementType(currentItems);
            chunks.Add(new ArrayCreationNode(span, arrId, arrId, elementType, null,
                currentItems, new AttributeCollection()));
        }

        if (chunks.Count == 0)
            return new ListCreationNode(span, _context.GenerateId("list"),
                _context.GenerateId("list"), "object", Array.Empty<ExpressionNode>(), new AttributeCollection());

        // Chain: first.Concat(second).Concat(third)...ToList()
        ExpressionNode result = chunks[0];
        for (var i = 1; i < chunks.Count; i++)
        {
            result = new CallExpressionNode(span, "Enumerable.Concat",
                new ExpressionNode[] { result, chunks[i] });
        }

        // Materialize to the target collection shape. Array targets must not
        // silently become List<T>, which is syntax-valid but type-invalid C#.
        result = new CallExpressionNode(span, $"Enumerable.{GetCollectionMaterializer(collection)}",
            new ExpressionNode[] { result });

        return result;
    }

    private string GetCollectionMaterializer(CollectionExpressionSyntax collection)
        => _semanticModel?.GetTypeInfo(collection).ConvertedType is IArrayTypeSymbol
            ? "ToArray"
            : "ToList";

    private ExpressionNode ConvertCheckedExpression(CheckedExpressionSyntax expression)
    {
        var keyword = expression.IsKind(SyntaxKind.CheckedExpression)
            ? "checked"
            : "unchecked";
        _context.RecordFeatureUsage($"{keyword}-expression");
        // Operand temporaries must not escape this lexical overflow scope.
        return new OverflowContextExpressionNode(
            GetTextSpan(expression),
            ConvertInPlace(expression.Expression, always: true),
            expression.IsKind(SyntaxKind.CheckedExpression));
    }

    private string? InferTypeFromExpression(ExpressionSyntax expr)
    {
        return expr switch
        {
            LiteralExpressionSyntax literal => literal.Kind() switch
            {
                SyntaxKind.StringLiteralExpression => "str",
                SyntaxKind.NumericLiteralExpression when literal.Token.Value is int => "i32",
                SyntaxKind.NumericLiteralExpression when literal.Token.Value is long => "i64",
                SyntaxKind.NumericLiteralExpression when literal.Token.Value is float => "f32",
                SyntaxKind.NumericLiteralExpression when literal.Token.Value is double => "f64",
                SyntaxKind.NumericLiteralExpression when literal.Token.Value is decimal => "decimal",
                SyntaxKind.TrueLiteralExpression or SyntaxKind.FalseLiteralExpression => "bool",
                SyntaxKind.CharacterLiteralExpression => "char",
                _ => null
            },
            _ => null
        };
    }

    private ExpressionNode ConvertImplicitObjectCreation(ImplicitObjectCreationExpressionSyntax implicitNew) =>
        WithoutHoistedInitializerValues(implicitNew, () => ConvertImplicitObjectCreationCore(implicitNew));

    private ExpressionNode ConvertImplicitObjectCreationCore(ImplicitObjectCreationExpressionSyntax implicitNew)
    {
        if (implicitNew.ArgumentList.Arguments.Any(argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None)))
            throw EscalateExpression(implicitNew, "ref-parameter");
        if (HasDictionaryInitializerOperations(implicitNew.Initializer))
            return PreserveDictionaryInitializer(implicitNew);
        if (InitializerPreservationReason(implicitNew) is { } preservationReason)
            return PreserveInitializer(implicitNew, preservationReason);

        // Try to infer the target type from the surrounding syntax context
        var inferredType = InferTargetType(implicitNew);

        // Convert target-typed new: new() or new(args)
        if (implicitNew.ArgumentList == null || implicitNew.ArgumentList.Arguments.Count == 0)
        {
            if (inferredType != null)
            {
                _context.RecordFeatureUsage("target-typed-new");
                _context.IncrementConverted();
                var inits = new List<ObjectInitializerAssignment>();
                if (implicitNew.Initializer != null)
                {
                    foreach (var expr in implicitNew.Initializer.Expressions)
                    {
                        if (expr is AssignmentExpressionSyntax assignment)
                        {
                            var val = ConvertExpression(assignment.Right);
                            // Convert block-level collections to inline for initializer values
                            if (IsBlockLevelCollection(val))
                                val = ConvertBlockLevelCollectionToNew(val, ExtractTypeHint(assignment.Right));
                            inits.Add(new ObjectInitializerAssignment(
                                assignment.Left.ToString(), val));
                        }
                    }
                }
                return new NewExpressionNode(GetTextSpan(implicitNew), inferredType, new List<string>(), new List<ExpressionNode>(), inits);
            }
            // #1524: `default` would drop the initializer (and the object) entirely. Without an
            // initializer it still drops the object: `new()` of a class is an instance, `default`
            // is null. An unknown target type is preserved, never guessed.
            return PreserveInitializer(implicitNew, "target-typed-initializer");
        }

        // An unknown target is preserved: `new object(args)` names a type the original never
        // created (CS1729, or a different constructor when one happens to match).
        if (inferredType == null)
            return PreserveInitializer(implicitNew, "target-typed-initializer");
        _context.RecordFeatureUsage("target-typed-new");
        _context.IncrementConverted();
        var typeName = inferredType;
        var args = ConvertOrderedExpressions(implicitNew.ArgumentList.Arguments.Select(a => a.Expression));
        for (var index = 0; index < args.Count; index++)
        {
            if (IsBlockLevelCollection(args[index]))
            {
                args[index] = ConvertBlockLevelCollectionToNew(args[index],
                    ExtractTypeHint(implicitNew.ArgumentList.Arguments[index].Expression));
            }
        }
        var initializers = new List<ObjectInitializerAssignment>();
        if (implicitNew.Initializer != null)
        {
            foreach (var expr in implicitNew.Initializer.Expressions)
            {
                if (expr is AssignmentExpressionSyntax assignment)
                {
                    var val = ConvertExpression(assignment.Right);
                    // Convert block-level collections to inline for initializer values
                    if (IsBlockLevelCollection(val))
                        val = ConvertBlockLevelCollectionToNew(val, ExtractTypeHint(assignment.Right));
                    initializers.Add(new ObjectInitializerAssignment(
                        assignment.Left.ToString(), val));
                }
            }
        }
        var argumentNames = implicitNew.ArgumentList.Arguments.Any(argument => argument.NameColon != null)
            ? implicitNew.ArgumentList.Arguments.Select(argument => argument.NameColon?.Name.Identifier.ValueText).ToArray()
            : null;
        return new NewExpressionNode(GetTextSpan(implicitNew), typeName, new List<string>(), args, initializers,
            argumentNames: argumentNames);
    }

    /// <summary>
    /// Tries to infer the target type for a target-typed new() expression
    /// by walking up the syntax tree to the declaring context.
    /// </summary>
    private string? InferTargetType(ImplicitObjectCreationExpressionSyntax implicitNew)
    {
        // First, try to use the semantic model for precise type inference
        var semanticType = TryInferTypeFromSemanticModel(implicitNew);
        if (semanticType != null)
            return semanticType;

        var parent = implicitNew.Parent;

        // Case 1: Variable declaration: Type x = new();
        if (parent is EqualsValueClauseSyntax equalsValue)
        {
            if (equalsValue.Parent is VariableDeclaratorSyntax declarator
                && declarator.Parent is VariableDeclarationSyntax declaration
                && !declaration.Type.IsVar)
            {
                return TypeMapper.CSharpToCalor(declaration.Type.ToString());
            }
            // Property initializer: Type Prop { get; } = new();
            if (equalsValue.Parent is PropertyDeclarationSyntax property)
            {
                return TypeMapper.CSharpToCalor(property.Type.ToString());
            }
        }

        // Case 2: Assignment: x = new();
        if (parent is AssignmentExpressionSyntax assignment)
        {
            // Try to get the left-hand side type from the semantic model
            if (_semanticModel != null)
            {
                try
                {
                    var lhsType = _semanticModel.GetTypeInfo(assignment.Left).Type;
                    if (lhsType != null && lhsType.SpecialType != SpecialType.System_Object && lhsType.TypeKind != TypeKind.Error)
                        return TypeMapper.CSharpToCalor(lhsType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                }
                catch (Exception) { /* fall through — semantic model queries can fail */ }
            }
            return null;
        }

        // Case 2b: Inside initializer expression (array, collection, or object initializer)
        // e.g., new[] { new("M", 1000), ... } or List<T> { new(), ... }
        if (parent is InitializerExpressionSyntax)
        {
            var elementType = InferElementTypeFromInitializer(implicitNew);
            if (elementType != null)
                return elementType;
        }

        // Case 2c: Inside collection expression — [ new("M", 1000), ... ]
        // Parent is ExpressionElementSyntax, grandparent is CollectionExpressionSyntax
        if (parent is ExpressionElementSyntax expressionElement
            && expressionElement.Parent is CollectionExpressionSyntax collectionExpr)
        {
            var elementType = InferElementTypeFromCollectionExpression(collectionExpr);
            if (elementType != null)
                return elementType;
        }

        // Case 3a: Throw statement — throw new("msg");
        // Case 3b: Throw expression — x ?? throw new("msg")
        if (parent is ThrowStatementSyntax or ThrowExpressionSyntax)
        {
            return "Exception";
        }

        // Case 4: Parameter default value — void Foo(Type x = new())
        if (parent is EqualsValueClauseSyntax evc
            && evc.Parent is ParameterSyntax parameter
            && parameter.Type != null)
        {
            return TypeMapper.CSharpToCalor(parameter.Type.ToString());
        }

        // Case 5: Cast expression — (Type)new()
        if (parent is CastExpressionSyntax cast)
        {
            return TypeMapper.CSharpToCalor(cast.Type.ToString());
        }

        // Case 6: Return statement in method — use method return type
        if (parent is ReturnStatementSyntax || parent is ArrowExpressionClauseSyntax)
        {
            // Walk up the syntax tree to find the enclosing member declaration.
            // Bail out if we cross a lambda/local function boundary to avoid
            // inferring the outer method's return type instead of the inner scope's.
            var ancestor = parent;
            while (ancestor != null)
            {
                switch (ancestor)
                {
                    case ParenthesizedLambdaExpressionSyntax:
                    case SimpleLambdaExpressionSyntax:
                    case AnonymousMethodExpressionSyntax:
                        return null; // can't infer across lambda/delegate boundary without semantic model
                    case LocalFunctionStatementSyntax localFunc:
                    {
                        var rt = localFunc.ReturnType.ToString();
                        if (localFunc.Modifiers.Any(SyntaxKind.AsyncKeyword))
                            rt = UnwrapTaskType(rt);
                        return rt is "void" or "var" ? null : TypeMapper.CSharpToCalor(rt);
                    }
                    case MethodDeclarationSyntax method:
                    {
                        var rt = method.ReturnType.ToString();
                        if (method.Modifiers.Any(SyntaxKind.AsyncKeyword))
                            rt = UnwrapTaskType(rt);
                        return rt is "void" or "var" ? null : TypeMapper.CSharpToCalor(rt);
                    }
                    case PropertyDeclarationSyntax property:
                        return TypeMapper.CSharpToCalor(property.Type.ToString());
                    case OperatorDeclarationSyntax op:
                        return TypeMapper.CSharpToCalor(op.ReturnType.ToString());
                    case ConversionOperatorDeclarationSyntax:
                        return null; // conversion operators don't have a named return type to infer from
                }
                ancestor = ancestor.Parent;
            }
            return null;
        }

        return null;
    }

    /// <summary>
    /// Uses the Roslyn SemanticModel to infer the converted type of an implicit
    /// object creation expression (target-typed new). Falls back to null if the
    /// semantic model is unavailable or the type cannot be resolved.
    /// </summary>
    private string? TryInferTypeFromSemanticModel(ImplicitObjectCreationExpressionSyntax implicitNew)
    {
        if (_semanticModel == null)
            return null;

        try
        {
            var typeInfo = _semanticModel.GetTypeInfo(implicitNew);
            var type = typeInfo.ConvertedType ?? typeInfo.Type;
            if (type != null
                && type.SpecialType != SpecialType.System_Object
                && type.TypeKind != TypeKind.Error)
            {
                var displayString = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                if (!string.IsNullOrEmpty(displayString) && displayString != "?" && displayString != "object")
                    return TypeMapper.CSharpToCalor(displayString);
            }
        }
        catch (Exception)
        {
            // Semantic model queries can fail if compilation has errors; fall through
        }

        return null;
    }

    /// <summary>
    /// Infers the element type for a target-typed new() inside an initializer expression
    /// (e.g., array initializer, collection initializer) by walking up the syntax tree
    /// to find the declaring type and extracting its element type.
    /// </summary>
    private string? InferElementTypeFromInitializer(ImplicitObjectCreationExpressionSyntax implicitNew)
    {
        // Walk up through nested initializers to find the creation expression or declaration
        SyntaxNode? current = implicitNew.Parent;
        while (current is InitializerExpressionSyntax)
            current = current.Parent;

        // Case A: Inside explicit array creation — new Type[] { new(), ... }
        if (current is ArrayCreationExpressionSyntax arrayCreation)
        {
            var elementType = arrayCreation.Type.ElementType.ToString();
            return TypeMapper.CSharpToCalor(elementType);
        }

        // Case B: Inside implicit array creation — new[] { new(), ... }
        // Walk further up to find the declaration that provides the array element type
        if (current is ImplicitArrayCreationExpressionSyntax)
        {
            var outerParent = current.Parent;
            if (outerParent is EqualsValueClauseSyntax evc2)
            {
                if (evc2.Parent is VariableDeclaratorSyntax vd2
                    && vd2.Parent is VariableDeclarationSyntax decl2
                    && !decl2.Type.IsVar)
                {
                    var typeStr = decl2.Type.ToString().TrimEnd('[', ']');
                    if (!string.IsNullOrEmpty(typeStr))
                        return TypeMapper.CSharpToCalor(typeStr);
                }
                if (evc2.Parent is PropertyDeclarationSyntax prop2)
                {
                    var typeStr = prop2.Type.ToString().TrimEnd('[', ']');
                    if (!string.IsNullOrEmpty(typeStr))
                        return TypeMapper.CSharpToCalor(typeStr);
                }
            }
        }

        // Case C: Inside explicit object creation with collection initializer
        // e.g., new List<T> { new(), new() }
        if (current is ObjectCreationExpressionSyntax objCreation)
        {
            var typeStr = objCreation.Type.ToString();
            var elementType = ExtractGenericTypeArgument(typeStr);
            if (elementType != null)
                return TypeMapper.CSharpToCalor(elementType);
        }

        // Case D: Field/variable declaration with array type, reached via EqualsValueClause
        if (current is EqualsValueClauseSyntax evc3)
        {
            if (evc3.Parent is VariableDeclaratorSyntax vd3
                && vd3.Parent is VariableDeclarationSyntax decl3
                && !decl3.Type.IsVar)
            {
                var typeStr = decl3.Type.ToString();
                if (typeStr.EndsWith("[]"))
                {
                    var elementType = typeStr[..^2];
                    return TypeMapper.CSharpToCalor(elementType);
                }
                var genericArg = ExtractGenericTypeArgument(typeStr);
                if (genericArg != null)
                    return TypeMapper.CSharpToCalor(genericArg);
            }
        }

        return null;
    }

    /// <summary>
    /// Infers the element type for a target-typed new() inside a C# 12 collection expression
    /// (e.g., [new("M", 1000), ...]) by walking up to the declaring variable/property.
    /// </summary>
    private string? InferElementTypeFromCollectionExpression(CollectionExpressionSyntax collectionExpr)
    {
        var parent = collectionExpr.Parent;

        // Collection expression as field/variable initializer: Type[] x = [ new(), ... ]
        if (parent is EqualsValueClauseSyntax evc)
        {
            if (evc.Parent is VariableDeclaratorSyntax vd
                && vd.Parent is VariableDeclarationSyntax decl
                && !decl.Type.IsVar)
            {
                return ExtractElementTypeFromDeclarationType(decl.Type.ToString());
            }
            if (evc.Parent is PropertyDeclarationSyntax prop)
            {
                return ExtractElementTypeFromDeclarationType(prop.Type.ToString());
            }
        }

        // Collection expression as return value — walk up to method
        if (parent is ReturnStatementSyntax or ArrowExpressionClauseSyntax)
        {
            var ancestor = parent;
            while (ancestor != null)
            {
                if (ancestor is MethodDeclarationSyntax method)
                {
                    return ExtractElementTypeFromDeclarationType(method.ReturnType.ToString());
                }
                if (ancestor is PropertyDeclarationSyntax prop)
                {
                    return ExtractElementTypeFromDeclarationType(prop.Type.ToString());
                }
                ancestor = ancestor.Parent;
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts the element type from a declaration type string.
    /// Handles arrays (T[]) and single-type-argument generics (List&lt;T&gt;).
    /// </summary>
    private string? ExtractElementTypeFromDeclarationType(string typeStr)
    {
        // Array type: T[] → T
        if (typeStr.EndsWith("[]"))
        {
            var elementType = typeStr[..^2];
            if (!string.IsNullOrEmpty(elementType))
                return TypeMapper.CSharpToCalor(elementType);
        }
        // Generic type: List<T> → T, IEnumerable<T> → T
        var genericArg = ExtractGenericTypeArgument(typeStr);
        if (genericArg != null)
            return TypeMapper.CSharpToCalor(genericArg);
        return null;
    }

    /// <summary>
    /// Extracts the first generic type argument from a type string.
    /// e.g., "List&lt;string&gt;" → "string", "Dictionary&lt;string, int&gt;" → null (multi-arg).
    /// Returns null if the type is not a single-argument generic or cannot be parsed.
    /// </summary>
    private static string? ExtractGenericTypeArgument(string typeStr)
    {
        var openAngle = typeStr.IndexOf('<');
        if (openAngle < 0) return null;
        var closeAngle = typeStr.LastIndexOf('>');
        if (closeAngle <= openAngle) return null;
        var inner = typeStr[(openAngle + 1)..closeAngle].Trim();
        // Only return for single-type-argument generics (no commas at top level)
        // Count angle bracket depth to avoid splitting on commas inside nested generics
        var depth = 0;
        foreach (var ch in inner)
        {
            if (ch == '<') depth++;
            else if (ch == '>') depth--;
            else if (ch == ',' && depth == 0) return null; // multi-arg: cannot extract single element type
        }
        return inner;
    }

    private ThrowExpressionNode ConvertThrowExpression(ThrowExpressionSyntax throwExpr)
    {
        _context.RecordFeatureUsage("throw-expression");
        _context.IncrementConverted();
        var inner = ConvertExpression(throwExpr.Expression);
        return new ThrowExpressionNode(GetTextSpan(throwExpr), inner);
    }

    private ExpressionNode ConvertDefaultExpression(DefaultExpressionSyntax defaultExpr)
    {
        _context.RecordFeatureUsage("default-expression");
        _context.IncrementConverted();
        // #1528: dispatch on the resolved type, not its spelling (`using Single = System.Int32;`).
        var type = _semanticModel?.GetTypeInfo(defaultExpr.Type).Type;
        var typeName = type == null ? defaultExpr.Type.ToString()
            : type.SpecialType == SpecialType.None ? ""
            : type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        return PrimitiveDefaultValue(typeName, GetTextSpan(defaultExpr))
            ?? DefaultValue(defaultExpr, GetTextSpan(defaultExpr));
    }

    private static ExpressionNode? PrimitiveDefaultValue(string typeName, TextSpan span)
        => typeName switch
        {
            "int" or "Int32" => new IntLiteralNode(span, 0),
            "long" or "Int64" => new IntLiteralNode(span, 0) { IsLong = true },
            "sbyte" or "byte" or "short" or "ushort" or "uint" or "ulong" or "nint" or "nuint" or "char" =>
                new TypeOperationNode(span, TypeOp.Cast, new IntLiteralNode(span, 0), typeName),
            "IntPtr" => new TypeOperationNode(span, TypeOp.Cast, new IntLiteralNode(span, 0), "nint"),
            "UIntPtr" => new TypeOperationNode(span, TypeOp.Cast, new IntLiteralNode(span, 0), "nuint"),
            // #1528: keep the literal's width; a plain 0.0 is a double.
            "double" or "Double" => new FloatLiteralNode(span, 0.0),
            "float" or "Single" => new FloatLiteralNode(span, 0.0) { IsSingle = true },
            "decimal" or "Decimal" => new DecimalLiteralNode(span, 0m),
            "bool" or "Boolean" => new BoolLiteralNode(span, false),
            "string" or "String" => new ReferenceNode(span, "null"),
            _ => null
        };

    private ExpressionNode ConvertTupleExpression(TupleExpressionSyntax tuple)
    {
        if (ContainsInitializerCreation(tuple))
            return PreserveInitializerContainer(tuple, "tuple");
        _context.RecordFeatureUsage("tuple-literal");
        _context.IncrementConverted();
        var elements = ConvertOrderedExpressions(tuple.Arguments.Select(a => a.Expression));
        for (var index = 0; index < elements.Count; index++)
        {
            if (IsBlockLevelCollection(elements[index]))
            {
                elements[index] = ConvertBlockLevelCollectionToNew(elements[index],
                    ExtractTypeHint(tuple.Arguments[index].Expression));
            }
        }
        return new TupleLiteralNode(GetTextSpan(tuple), elements);
    }

    private static bool IsTupleAssignment(AssignmentExpressionSyntax assignment)
        => FeatureSupport.IsTupleAssignment(assignment);

    private StatementNode ConvertTupleAssignmentStatement(AssignmentExpressionSyntax assignment, TextSpan span)
    {
        _context.RecordFeatureUsage("tuple-deconstruction");
        _context.IncrementConverted();

        // Keep the assignment atomic: C# evaluates targets, then RHS values and
        // conversions, then writes. Splitting it loses aliases and struct storage.
        // Only operands the Calor serializer never hoists are certified here.
        if (assignment.Left is TupleExpressionSyntax left
            && left.Arguments.All(a => a.Expression is IdentifierNameSyntax)
            && (assignment.Right is IdentifierNameSyntax
                || assignment.Right is TupleExpressionSyntax right
                    && right.Arguments.All(a => a.Expression is IdentifierNameSyntax or LiteralExpressionSyntax)))
        {
            return new AssignmentStatementNode(span,
                ConvertExpression(assignment.Left), ConvertExpression(assignment.Right));
        }

        return PreserveRawStatement(
            span, assignment.ToString() + ";", "tuple-deconstruction",
            "Tuple assignment preserved atomically to retain target evaluation, conversions and writes.",
            assignment.GetLocation().GetLineSpan().StartLinePosition.Line + 1, assignment);
    }

    private List<StatementNode>? TryConvertTupleDeclaration(
        AssignmentExpressionSyntax assignment, TextSpan span)
    {
        // Scalar local declarations themselves have no evaluation effects. Bind
        // their actual Roslyn-inferred types, then let one C# tuple assignment
        // perform deconstruction (including a user-defined Deconstruct method).
        // Return the group to ConvertBlock, never hoist declarations through
        // pending statements across an embedded-statement or switch-arm scope.
        if (_semanticModel == null
            || !IsTupleAssignment(assignment)
            || assignment.Parent is not ExpressionStatementSyntax { Parent: BlockSyntax }
            || assignment.Left is not DeclarationExpressionSyntax
            {
                Type: IdentifierNameSyntax { Identifier.ValueText: "var" },
                Designation: ParenthesizedVariableDesignationSyntax designation
            }
            || !(assignment.Right is IdentifierNameSyntax
                || assignment.Right is InvocationExpressionSyntax
                {
                    Expression: IdentifierNameSyntax,
                    ArgumentList.Arguments.Count: 0
                }))
            return null;

        var locals = new List<(string Name, string Type)>();
        foreach (var variable in designation.Variables)
        {
            if (variable is not SingleVariableDesignationSyntax single
                || _semanticModel.GetDeclaredSymbol(single) is not ILocalSymbol local
                || local.Type.SpecialType is not (SpecialType.System_Int32
                    or SpecialType.System_String or SpecialType.System_Double
                    or SpecialType.System_Boolean))
                return null;
            locals.Add((single.Identifier.ValueText,
                TypeMapper.CSharpToCalor(local.Type.ToDisplayString())));
        }

        _context.RecordFeatureUsage("tuple-deconstruction");
        _context.IncrementConverted();
        var statements = new List<StatementNode>();
        foreach (var local in locals)
        {
            statements.Add(new BindStatementNode(span, local.Name, local.Type,
                isMutable: true, initializer: null, new AttributeCollection()));
        }
        var value = ConvertExpression(assignment.Right);
        FlushPendingStatements(statements);
        statements.Add(new AssignmentStatementNode(span,
            new TupleLiteralNode(span, locals.Select(local =>
                (ExpressionNode)new ReferenceNode(span, local.Name, isVerbatim: true)).ToList()),
            value));
        return statements;
    }

    private ExpressionNode ConvertAssignmentExpression(AssignmentExpressionSyntax assignment)
    {
        // The value of a deconstruction assignment is not its unevaluated RHS.
        if (IsTupleAssignment(assignment))
            throw EscalateExpression(assignment, "tuple-deconstruction");
        // #1574: an assignment used as a value (a = b = G(), int z = y = G(), return x = G())
        // is hoisted before its statement. That is faithful only when nothing in the statement
        // runs before it and every target of the chain evaluates nothing; otherwise the
        // statement is kept as C#.
        var span = GetTextSpan(assignment);
        if (!IsSingleEvaluationAssignmentSite(assignment))
            throw EscalateExpression(assignment, "embedded-assignment");
        _context.IncrementConverted();
        var target = ConvertExpression(assignment.Left);
        var targetType = AssignmentTargetType(assignment.Left)!;

        if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
        {
            // The right-hand side runs once. C# converts it to the target's type, assigns that
            // value, and the expression's value is that converted value (never a constant, so
            // a literal is not reused: constant conversions would apply again). A typed temp
            // holds it, unless it is an inner assignment's temp of exactly the target's type.
            var right = Unparen(assignment.Right);
            var value = ConvertExpression(assignment.Right);
            var reuse = right is AssignmentExpressionSyntax inner
                && inner.IsKind(SyntaxKind.SimpleAssignmentExpression)
                && SymbolEqualityComparer.Default.Equals(AssignmentTargetType(inner.Left), targetType);
            if (!reuse)
            {
                // The Calor emitter writes a collection or array initializer with its own type,
                // not the binding's, so the temp would skip the conversion to the target type.
                if (value is ListCreationNode or DictionaryCreationNode or SetCreationNode
                        or ArrayCreationNode or MultiDimArrayCreationNode
                    && !_semanticModel!.GetConversion(right).IsIdentity)
                    throw EscalateExpression(assignment, "embedded-assignment");
                // Mutable only for its name-first header (`§B{~t:W}`): the type-first immutable
                // form `§B{W:t}` reads a user type name as the binding name.
                var tempType = TempTypeName(assignment.Left, targetType, assignment.SpanStart)
                    ?? throw EscalateExpression(assignment, "embedded-assignment");
                var temp = _context.GenerateId("_asg");
                _pendingStatements.Add(new BindStatementNode(span, temp, tempType, isMutable: true,
                    value, new AttributeCollection()));
                value = new ReferenceNode(span, temp);
            }
            _pendingStatements.Add(new AssignmentStatementNode(span, target, value));
            return value;
        }

        // #774: a compound assignment in expression context must not ignore its
        // operator (the old behavior turned `x += 1` into `x = 1`). Hoist the
        // equivalent native store; the expression's value is the
        // updated target, re-read (IsSingleEvaluationAssignmentSite allows only
        // variables and fields here, whose read has no effect). Unmapped
        // operators escalate to interop.
        var compOp = MapCompoundAssignmentOperator(assignment.Kind())
            ?? throw EscalateExpression(assignment, "unsupported-compound-assignment");
        // Codex round 3: user-defined update operators and dynamic operations, as for statements.
        if (UsesUserDefinedUpdateOperator(assignment) || IsDynamicTyped(assignment.Left) || IsDynamicTyped(assignment.Right))
            throw EscalateExpression(assignment, "embedded-assignment");
        // #1574: `n ??= v` has the underlying type of a nullable value target, so re-reading
        // `n` would change the expression's type.
        if (compOp == CompoundAssignmentOperator.NullCoalesce)
            throw EscalateExpression(assignment, "embedded-assignment");

        // #1574: C# reads the target before the right-hand side runs; anything the right-hand
        // side hoists would run before that read.
        var pendingBefore = _pendingStatements.Count;
        var rhs = ConvertExpression(assignment.Right);
        if (_pendingStatements.Count != pendingBefore)
            throw EscalateExpression(assignment, "embedded-assignment");
        // #1634: a small integral target keeps C#'s implicit narrowing cast.
        ExpressionNode updatedValue = new BinaryOperationNode(span, ToBinaryOperator(compOp), target, rhs);
        if (NarrowingCastType(assignment, assignment.Left) is { } castType)
            updatedValue = new TypeOperationNode(span, TypeOp.Cast, updatedValue, castType);
        _pendingStatements.Add(new AssignmentStatementNode(span, target, updatedValue));

        return ConvertExpression(assignment.Left);
    }

    /// <summary>
    /// #1574: whether an assignment used as a value can be hoisted before its statement as
    /// <c>temp = rhs; target = temp</c>. The chain it belongs to (through parentheses and
    /// enclosing simple assignments whose right side it is) must be a whole expression
    /// statement, the initializer of a single local declaration, or a returned value, so nothing
    /// else in the statement runs before it. Every target in the chain must evaluate nothing
    /// before the right-hand side (a variable, a field or a non-ref property of <c>this</c> or a
    /// type), so C#'s target-first order is unobservable, and must have an expressible type for
    /// the temp. A compound assignment's target is re-read, so it must be a variable or field.
    /// </summary>
    private bool IsSingleEvaluationAssignmentSite(AssignmentExpressionSyntax assignment)
    {
        if (_semanticModel == null || assignment.SyntaxTree != _semanticModel.SyntaxTree)
            return false;
        SyntaxNode top = assignment;
        while (top.Parent is ParenthesizedExpressionSyntax
               || top.Parent is AssignmentExpressionSyntax outer && outer.IsKind(SyntaxKind.SimpleAssignmentExpression)
                  && Unparen(outer.Right) == Unparen(top) && !IsTupleAssignment(outer))
            top = top.Parent;
        // The statement must sit in a statement list: a block, or (#1632) an unbraced
        // if/else/loop/using/lock/fixed body, a switch section or a labeled statement, which
        // ConvertStatementInto converts as its own list, so hoisted statements land right
        // before it.
        var siteOk = top.Parent switch
        {
            ExpressionStatementSyntax statement => IsStatementListPosition(statement),
            ReturnStatementSyntax statement => IsStatementListPosition(statement),
            EqualsValueClauseSyntax
            {
                Parent: VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax
                    {
                        Variables.Count: 1,
                        Parent: LocalDeclarationStatementSyntax local
                    }
                }
            } => local.UsingKeyword.IsKind(SyntaxKind.None) && !local.IsConst && IsStatementListPosition(local),
            EqualsValueClauseSyntax
            {
                Parent: VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax
                    {
                        Variables.Count: 1,
                        Type: not RefTypeSyntax,
                        Parent: ForStatementSyntax
                    }
                }
            } => true,
            _ => false,
        };
        if (!siteOk)
            return false;
        // `int x = x = 1;` assigns the local being declared, which the hoist would do before
        // its declaration.
        var declared = top.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
            ? _semanticModel.GetDeclaredSymbol(declarator) : null;
        for (var node = Unparen(top) as AssignmentExpressionSyntax; node != null;
             node = node == assignment ? null : Unparen(node.Right) as AssignmentExpressionSyntax)
        {
            if (AssignmentTargetType(node.Left) == null
                || declared != null && SymbolEqualityComparer.Default.Equals(_semanticModel.GetSymbolInfo(node.Left).Symbol, declared))
                return false;
            if (!node.IsKind(SyntaxKind.SimpleAssignmentExpression)
                && _semanticModel.GetSymbolInfo(node.Left).Symbol is not (ILocalSymbol or IParameterSymbol or IFieldSymbol))
                return false;
        }
        return true;
    }

    /// <summary>
    /// #1632: whether a statement is converted by ConvertStatementInto as an element of a statement
    /// list (a block, a switch section, an unbraced body, a labeled statement), so statements
    /// hoisted while converting it are placed right before it.
    /// </summary>
    private static bool IsStatementListPosition(StatementSyntax statement) => statement.Parent switch
    {
        BlockSyntax or SwitchSectionSyntax or LabeledStatementSyntax => true,
        IfStatementSyntax parent => parent.Statement == statement,
        ElseClauseSyntax => true,
        WhileStatementSyntax parent => parent.Statement == statement,
        DoStatementSyntax parent => parent.Statement == statement,
        ForStatementSyntax parent => parent.Statement == statement,
        CommonForEachStatementSyntax parent => parent.Statement == statement,
        UsingStatementSyntax parent => parent.Statement == statement,
        LockStatementSyntax parent => parent.Statement == statement,
        FixedStatementSyntax parent => parent.Statement == statement,
        _ => false,
    };

    /// <summary>#1574: the declared type of an assignment target that evaluates nothing before
    /// the right-hand side, or null when the target is anything else or its type is not
    /// expressible as a Calor binding type.</summary>
    private ITypeSymbol? AssignmentTargetType(ExpressionSyntax left)
    {
        left = Unparen(left);
        var nameOnly = left is IdentifierNameSyntax
            || left is MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression } access
                && (access.Expression is ThisExpressionSyntax
                    || _semanticModel!.GetSymbolInfo(access.Expression).Symbol is INamedTypeSymbol);
        if (!nameOnly)
            return null;
        var symbol = _semanticModel!.GetSymbolInfo(left).Symbol;
        // #1574 (Codex round 3, verification): a nullability contract (`[AllowNull] string F`,
        // `[param: AllowNull] set`, `[return: MaybeNull] get`) lets the target accept or produce
        // what a temp of its declared type would not, so such a target is not lowered.
        if (symbol != null && HasNullabilityContract(symbol))
            return null;
        var type = symbol switch
        {
            ILocalSymbol local => local.Type,
            IParameterSymbol parameter => parameter.Type,
            IFieldSymbol field => field.Type,
            IPropertySymbol { IsIndexer: false, ReturnsByRef: false, ReturnsByRefReadonly: false } property => property.Type,
            _ => null,
        };
        return type is { IsRefLikeType: false } && IsExpressibleType(type) ? type : null;
    }

    private static bool HasNullabilityContract(ISymbol symbol)
    {
        static bool Any(IEnumerable<AttributeData> attributes) => attributes.Any(attribute =>
            attribute.AttributeClass is { } type
            && type.ContainingNamespace?.ToDisplayString() == "System.Diagnostics.CodeAnalysis"
            && type.Name.Contains("Null", StringComparison.Ordinal));
        return Any(symbol.GetAttributes()) || symbol switch
        {
            IPropertySymbol property => property.SetMethod is { } setter
                    && (Any(setter.GetAttributes()) || Any(setter.GetReturnTypeAttributes())
                        || setter.Parameters.Any(parameter => Any(parameter.GetAttributes())))
                || property.GetMethod is { } getter
                    && (Any(getter.GetAttributes()) || Any(getter.GetReturnTypeAttributes())),
            _ => false,
        };
    }

    /// <summary>#1574: whether a type, its element types and its type arguments can all be
    /// named in a binding header (no anonymous, error, dynamic or pointer types anywhere).</summary>
    private static bool IsExpressibleType(ITypeSymbol type) => type switch
    {
        { TypeKind: TypeKind.Error or TypeKind.Dynamic or TypeKind.Pointer or TypeKind.FunctionPointer } => false,
        { IsAnonymousType: true } => false,
        IArrayTypeSymbol array => IsExpressibleType(array.ElementType),
        INamedTypeSymbol named => named.CanBeReferencedByName
            && !ShadowsMappedTypeName(named)
            && named.TypeArguments.All(IsExpressibleType)
            && (named.ContainingType is null || IsExpressibleType(named.ContainingType)),
        ITypeParameterSymbol => true,
        _ => false,
    };

    /// <summary>
    /// #1574 (Codex round 2): the Calor type of the temp for a target. An oblivious reference
    /// target (`string` under `#nullable disable annotations`) accepts null without a warning,
    /// and the converter declares such a local or field as nullable (MapDeclarationType); the
    /// temp follows it, so the generated C# gains no CS8600. A target the converter declares
    /// without the annotation keeps the plain type. Nested oblivious shapes (type arguments,
    /// arrays) are not modeled, so they return null and the statement stays C#.
    /// </summary>
    private string? TempTypeName(ExpressionSyntax left, ITypeSymbol type, int position)
    {
        // #1574 (verification pass): the minimal display prefers a `using` alias
        // (`using I32 = N.Widget;` displays `I32`, which Calor reads as `int`). A display that
        // names any alias, or any identifier a type mapping would rewrite, is not used.
        var display = type.ToMinimalDisplayString(_semanticModel!, position, SymbolDisplayFormat.MinimallyQualifiedFormat);
        foreach (System.Text.RegularExpressions.Match identifier in
                 System.Text.RegularExpressions.Regex.Matches(display, @"@?[A-Za-z_][A-Za-z0-9_]*"))
        {
            var token = identifier.Value.TrimStart('@');
            if (SyntaxFacts.GetKeywordKind(token) != SyntaxKind.None && !identifier.Value.StartsWith('@'))
                continue; // `int`, `string`, ...: mapped by design
            if (_semanticModel!.LookupNamespacesAndTypes(position, name: token).Any(symbol => symbol is IAliasSymbol)
                || _semanticModel.LookupSymbols(position, name: token).Any(symbol => symbol is IAliasSymbol))
                return null;
        }
        var name = CalorTypeName(type, position);
        if (!type.IsReferenceType || type.NullableAnnotation != NullableAnnotation.None)
            return name;
        var model = _semanticModel!;
        var declaration = model.GetSymbolInfo(left).Symbol?.DeclaringSyntaxReferences
            .FirstOrDefault(reference => reference.SyntaxTree == model.SyntaxTree);
        var annotated = _hasEvaluatedNullableContext || declaration == null
            || model.GetNullableContext(declaration.Span.Start) is var context
                && !context.HasFlag(NullableContext.AnnotationsEnabled)
                && !context.HasFlag(NullableContext.AnnotationsContextInherited);
        if (!annotated)
            return name;
        return HasUnsupportedNestedObliviousShape(type) ? null : TypeMapper.AnnotateNullableReference(name);
    }

    // #1574 (Codex rounds 2, 3): a user type named like a mapped C# or Calor type (`N.String`,
    // `N.Str`) would be read back as the built-in type, so its simple name must survive every
    // mapping the binding header goes through unchanged.
    private static bool ShadowsMappedTypeName(INamedTypeSymbol named)
        => named.SpecialType == SpecialType.None
            && !(named.ContainingNamespace?.ToDisplayString() is { } ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)))
            && (TypeMapper.CSharpToCalor(named.Name) != named.Name
                || TypeMapper.CalorToCSharp(named.Name) != named.Name
                || Parsing.AttributeHelper.ExpandType(named.Name) != named.Name);

    /// <summary>
    /// Resolve primitive literal defaults from their contextual type. Keep the existing
    /// conservative C# preservation boundary when a member named <c>@default</c> is visible
    /// or declared in a containing or base type (#1573/#1574), rather than binding to that name.
    /// </summary>
    private ExpressionNode DefaultValue(SyntaxNode at, TextSpan span)
    {
        if (DefaultNameCollides(at))
            throw EscalateExpression(at, "default-member-collision");
        if (at is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.DefaultLiteralExpression)
            && _semanticModel?.GetTypeInfo(literal).ConvertedType is
                { IsValueType: true, SpecialType: not SpecialType.None } convertedType
            && PrimitiveDefaultValue(convertedType.ToDisplayString(
                SymbolDisplayFormat.MinimallyQualifiedFormat), span) is { } primitive)
            return primitive;
        // Native source has no bare `default` (types.mdx): a reference target takes `null`, and
        // any other target (struct, enum, type parameter) keeps its member as C#.
        if (at is LiteralExpressionSyntax defaultLiteral)
        {
            if (_semanticModel?.GetTypeInfo(defaultLiteral).ConvertedType is
                { IsReferenceType: true, TypeKind: not (TypeKind.Error or TypeKind.Dynamic) })
                return new ReferenceNode(span, "null");
            throw EscalateExpression(defaultLiteral, "default-expression");
        }
        if (at is LocalDeclarationStatementSyntax local)
        {
            var type = TypeMapper.ToSurfaceType(MapDeclarationType(local.Declaration.Type));
            if (type is not ("bool" or "string" or "object" or "string?" or "object?"
                or "sbyte" or "byte" or "short" or "ushort" or "int" or "uint"
                or "long" or "ulong" or "nint" or "nuint" or "char" or "float" or "double" or "decimal"))
            {
                // A resolved reference local can use null without default(T)'s primitive-only grammar.
                if (_semanticModel?.GetTypeInfo(local.Declaration.Type).Type is
                    { IsReferenceType: true, TypeKind: not (TypeKind.Error or TypeKind.Dynamic) })
                    return new ReferenceNode(span, "null");
                throw EscalateExpression(local, "default-expression", preserveMember: true);
            }
        }
        return new ReferenceNode(span, "default");
    }

    private bool DefaultNameCollides(SyntaxNode at)
    {
        if (_semanticModel == null || at.SyntaxTree != _semanticModel.SyntaxTree)
            return false;
        if (_semanticModel.LookupSymbols(at.SpanStart, name: "default").Length > 0)
            return true;
        var enclosing = _semanticModel.GetEnclosingSymbol(at.SpanStart);
        for (var type = enclosing as INamedTypeSymbol ?? enclosing?.ContainingType; type != null; type = type.ContainingType)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                if (!current.GetMembers("default").IsEmpty)
                    return true;
            }
        }
        return false;
    }

    private static ExpressionSyntax Unparen(ExpressionSyntax node) => (ExpressionSyntax)Unparen((SyntaxNode)node);

    private static SyntaxNode Unparen(SyntaxNode node)
    {
        while (node is ParenthesizedExpressionSyntax paren)
            node = paren.Expression;
        return node;
    }

    // The type as the source could spell it at that position (`W`, `List<int>`, `string?`).
    private string CalorTypeName(ITypeSymbol type, int position)
        => TypeMapper.CSharpToCalor(type.ToMinimalDisplayString(_semanticModel!, position,
            SymbolDisplayFormat.MinimallyQualifiedFormat.AddMiscellaneousOptions(
                SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier)));

    private ExpressionNode ConvertPrefixUnaryExpression(PrefixUnaryExpressionSyntax prefix)
    {
        if (prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
            return ConvertUpdateExpression(prefix, prefix.Operand, postfix: false);

        if (prefix.IsKind(SyntaxKind.UnaryPlusExpression))
        {
            if (_semanticModel?.GetOperation(prefix) is not Microsoft.CodeAnalysis.Operations.IUnaryOperation
                { OperatorMethod: null, Type: { } resultType }
                || !IsBuiltInUnaryPlusType(resultType)
                || _semanticModel.GetTypeInfo(prefix.Operand).Type is not { } operandType
                || !IsBuiltInUnaryPlusType(operandType))
                throw EscalateExpression(prefix, "unsupported-prefix-operator");

            // Unary numeric promotion is an identity or widening conversion, including
            // lifted nullable operands. A cast preserves the result type and one evaluation.
            var targetType = resultType is INamedTypeSymbol
                { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                ? $"System.Nullable<{CalorTypeName(nullable.TypeArguments[0], prefix.SpanStart)}>"
                : CalorTypeName(resultType, prefix.SpanStart);
            return new TypeOperationNode(GetTextSpan(prefix), TypeOp.Cast,
                ConvertExpression(prefix.Operand), targetType);
        }

        var operand = ConvertExpression(prefix.Operand);

        // #774: exhaustive SyntaxKind mapping — an unknown prefix operator must
        // NEVER silently become negation. User-defined unary plus stays preserved;
        // only proven built-in promotion is lowered above. AddressOf / pointer-deref /
        // index-from-end are dispatched earlier and never reach this method.
        var unaryOp = prefix.Kind() switch
        {
            SyntaxKind.UnaryMinusExpression => UnaryOperator.Negate,
            SyntaxKind.LogicalNotExpression => UnaryOperator.Not,
            SyntaxKind.BitwiseNotExpression => UnaryOperator.BitwiseNot,
            _ => throw EscalateExpression(prefix, "unsupported-prefix-operator")
        };

        return new UnaryOperationNode(GetTextSpan(prefix), unaryOp, operand);
    }

    private static bool IsBuiltInUnaryPlusType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            type = nullable.TypeArguments[0];
        return type.SpecialType is SpecialType.System_SByte or SpecialType.System_Byte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char
            or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal;
    }

    private IndexFromEndNode ConvertIndexFromEndExpression(PrefixUnaryExpressionSyntax node)
    {
        _context.RecordFeatureUsage("index-from-end");
        _context.IncrementConverted();
        var operand = ConvertExpression(node.Operand);
        return new IndexFromEndNode(GetTextSpan(node), operand);
    }

    private RangeExpressionNode ConvertRangeExpression(RangeExpressionSyntax rangeExpr)
    {
        _context.RecordFeatureUsage("range-expression");
        _context.IncrementConverted();
        var operands = ConvertOrderedExpressions(
            new[] { rangeExpr.LeftOperand, rangeExpr.RightOperand }.OfType<ExpressionSyntax>());
        var start = rangeExpr.LeftOperand != null ? operands[0] : null;
        var end = rangeExpr.RightOperand != null ? operands[^1] : null;
        return new RangeExpressionNode(GetTextSpan(rangeExpr), start, end);
    }

    private WithExpressionNode ConvertWithExpression(WithExpressionSyntax withExpr)
    {
        _context.RecordFeatureUsage("with-expression");
        _context.IncrementConverted();
        var target = ConvertExpression(withExpr.Expression);
        var assignments = new List<WithPropertyAssignmentNode>();
        var mark = _pendingStatements.Count;

        foreach (var expr in withExpr.Initializer.Expressions)
        {
            if (expr is AssignmentExpressionSyntax assignment)
            {
                var propName = assignment.Left.ToString();
                var value = ConvertExpression(assignment.Right);
                // Convert block-level collections to inline for §SET values
                if (IsBlockLevelCollection(value))
                {
                    var typeName = ExtractTypeHint(assignment.Right);
                    value = ConvertBlockLevelCollectionToNew(value, typeName);
                }
                assignments.Add(new WithPropertyAssignmentNode(GetTextSpan(expr), propName, value));
            }
            else
            {
                // Unexpected expression in with-initializer; convert as a named assignment using the expression text
                var value = ConvertExpression(expr);
                assignments.Add(new WithPropertyAssignmentNode(GetTextSpan(expr), expr.ToString(), value));
            }
        }
        if (HoistsHaveEffects(mark) || assignments.Any(assignment => EmitterMayHoist(assignment.Value)))
            throw EscalateExpression(withExpr, "compound-assignment-order");

        return new WithExpressionNode(GetTextSpan(withExpr), target, assignments);
    }

    private ExpressionNode ConvertPostfixUnaryExpression(PostfixUnaryExpressionSyntax postfix)
    {
        // Null-forgiving is runtime-neutral but no longer analysis-neutral once
        // nullable receiving boundaries are active. Calor has no equivalent
        // assertion syntax, so preserve the expression instead of silently
        // dropping the C# compiler's explicit flow-state override.
        if (postfix.OperatorToken.IsKind(SyntaxKind.ExclamationToken))
        {
            throw EscalateExpression(postfix, "null-forgiving-expression", preserveMember: true);
        }

        if (postfix.OperatorToken.IsKind(SyntaxKind.PlusPlusToken)
            || postfix.OperatorToken.IsKind(SyntaxKind.MinusMinusToken))
            return ConvertUpdateExpression(postfix, postfix.Operand, postfix: true);

        // For other postfix operators, use fallback
        return CreateFallbackExpression(postfix, "postfix-operator");
    }

    private ExpressionNode ConvertUpdateExpression(ExpressionSyntax update, ExpressionSyntax operandSyntax, bool postfix)
    {
        if (_conditionalRegionDepth > 0)
            return PreserveConditionalOperand(update);
        if (!HasStatementTemporaryContext(update))
            throw EscalateExpression(update, "compound-assignment-order");
        CheckUpdateHoist(update, operandSyntax);
        var operand = ConvertExpression(operandSyntax);
        var span = GetTextSpan(update);
        var original = _context.GenerateId("_pre");
        _pendingStatements.Add(new BindStatementNode(
            span, original, null, false, operand, new AttributeCollection()));
        ExpressionNode updated = new BinaryOperationNode(span,
            update.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PostIncrementExpression
                ? BinaryOperator.Add : BinaryOperator.Subtract,
            new ReferenceNode(span, original, isVerbatim: true), new IntLiteralNode(span, 1));
        if (_semanticModel != null && update.SyntaxTree == _semanticModel.SyntaxTree
            && NarrowingCastType(update, operandSyntax) is { } castType)
            updated = new TypeOperationNode(span, TypeOp.Cast, updated, castType);
        var result = original;
        if (!postfix)
        {
            result = _context.GenerateId("_preResult");
            _pendingStatements.Add(new BindStatementNode(
                span, result, null, false, updated, new AttributeCollection()));
            updated = new ReferenceNode(span, result);
        }
        _pendingStatements.Add(new AssignmentStatementNode(span, operand, updated));
        return new ReferenceNode(span, result);
    }

    /// <summary>
    /// #1633 audit: a postfix <c>x++</c> used as a value is hoisted as <c>_pre = x; x = _pre + 1</c>
    /// ahead of its statement, so it moves before every operand C# evaluates earlier. Escalates
    /// (the statement stays C#) when an earlier operand reads the operand's variable, when the
    /// operand is not a fixed local and an earlier operand has an effect, or when the operand's
    /// receiver or arguments have an effect (they would run twice).
    /// Operands already captured by eager lowering do not constrain the later hoist.
    /// </summary>
    private void CheckUpdateHoist(ExpressionSyntax update, ExpressionSyntax operandSyntax)
    {
        if (_semanticModel == null || update.SyntaxTree != _semanticModel.SyntaxTree)
            throw EscalateExpression(update, "compound-assignment-order");
        var model = _semanticModel;
        // Codex round 2: a user-defined ++/-- is not `_pre + 1`.
        if (model.GetOperation(update) is not Microsoft.CodeAnalysis.Operations.IIncrementOrDecrementOperation
            { OperatorMethod: null })
            throw EscalateExpression(update, "compound-assignment-order");
        var operand = Unparen(operandSyntax);
        if (IsDynamicTyped(operand))
            throw EscalateExpression(update, "compound-assignment-order");
        var parts = DecomposeAssignmentTarget(operand);
        var operandParts = parts is { HasParts: true } ? new[] { parts.Receiver! }.Concat(parts.Arguments ?? []).ToList() : [];
        if (parts == null ? !IsInertExpression(operand) : !operandParts.All(IsInertExpression))
            throw EscalateExpression(update, "compound-assignment-order");
        // Codex round 3: `_pre = b.P; b.P = _pre + 1` runs the getter between two evaluations of b.
        if (model.GetSymbolInfo(operand).Symbol is IPropertySymbol
            && !operandParts.All(part => IsFixedValue(part, [])))
            throw EscalateExpression(update, "compound-assignment-order");

        // The code that runs before the operand in C#: everything in the same statement (or
        // expression body) that ends before it, outside lambdas, except a plain variable that
        // is only the target of a simple assignment (its location evaluates nothing).
        SyntaxNode? root = update.Ancestors().FirstOrDefault(node => node is StatementSyntax
            or AnonymousFunctionExpressionSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax
                { Parent: not VariableDeclaratorSyntax { Parent.Parent: LocalDeclarationStatementSyntax } });
        if (root == null)
            return;
        var earlier = root.ChildNodes()
            .SelectMany(child => child.DescendantNodesAndSelf(node => node is not AnonymousFunctionExpressionSyntax))
            .OfType<ExpressionSyntax>()
            .Where(node => node.Span.End <= update.SpanStart && node is not AnonymousFunctionExpressionSyntax)
            .Where(node => !node.AncestorsAndSelf().OfType<ExpressionSyntax>()
                .Any(ancestor => _evaluatedOperands?.Contains(ancestor) == true))
            .Where(node => !(node is IdentifierNameSyntax
                && node.Parent is AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } target
                && target.Left == node))
            // The target of a whole-statement assignment: ConvertAssignmentStatement binds its
            // read, receiver and arguments ahead of whatever the right-hand side hoists.
            // #1677 (D): not when the postfix is inside that target (`a[x + x++] += 5`): its hoist
            // runs before the target's own earlier operands.
            .Where(node => !node.AncestorsAndSelf().Any(ancestor =>
                ancestor.Parent is AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax } statementAssignment
                && statementAssignment.Left == ancestor
                && !update.Ancestors().Contains(ancestor)))
            .ToList();
        if (earlier.Count == 0)
            return;

        var variable = model.GetSymbolInfo(operand).Symbol;
        foreach (var node in earlier)
        {
            var symbol = node is IdentifierNameSyntax or MemberAccessExpressionSyntax
                ? model.GetSymbolInfo(node).Symbol : null;
            if (variable != null && SymbolEqualityComparer.Default.Equals(symbol, variable))
                throw EscalateExpression(update, "compound-assignment-order");
            static bool IsAlias(ISymbol? candidate) =>
                candidate is IParameterSymbol { RefKind: not RefKind.None }
                    or ILocalSymbol { RefKind: not RefKind.None };
            if (IsAlias(variable) && (IsAlias(symbol) || symbol is IFieldSymbol)
                || IsAlias(symbol) && variable is IFieldSymbol)
                throw EscalateExpression(update, "compound-assignment-order");
            // Codex round 2: even for a local operand, an earlier operation that can throw (or call
            // user code) must not see, or be preceded by, the increment.
            if (MayActOrThrow(node))
                throw EscalateExpression(update, "compound-assignment-order");
        }
    }

    /// <summary>
    /// Hoists complex expression nodes (§NEW, §LAM) from argument lists to temp bindings.
    /// The parser cannot handle these nested inside §C or constructor initializer arguments.
    /// #1132: arrays are not hoisted. The inline `§ARR{…} … §/ARR{…}` form parses as an
    /// argument, and hoisting ran its elements before the earlier arguments.
    /// </summary>
    private void HoistComplexArguments(List<ExpressionNode> args, SeparatedSyntaxList<ArgumentSyntax>? syntax = null)
    {
        int last;
        // An earlier argument stays in place when it evaluates nothing (a literal, a
        // lambda) or nothing a later argument can change: a local or parameter read.
        // A ref/out/in argument must stay storage. Without syntax, storage shapes stay.
        bool InPlace(int i)
        {
            if (args[i] is IntLiteralNode or StringLiteralNode or BoolLiteralNode or FloatLiteralNode
                or DecimalLiteralNode or LambdaExpressionNode or ThisExpressionNode)
                return true;
            if (syntax is not { } list || i >= list.Count)
                return args[i] is ReferenceNode or FieldAccessNode or ArrayAccessNode or MultiDimArrayAccessNode;
            // `null` / `default` take their type from the parameter, so they cannot be bound
            // to an untyped temp (Codex round 2); they evaluate nothing either.
            return !list[i].RefKindKeyword.IsKind(SyntaxKind.None)
                || list[i].Expression is LiteralExpressionSyntax or DefaultExpressionSyntax
                // A constant evaluates nothing, and its constant conversions need it in place.
                || _semanticModel != null && list[i].SyntaxTree == _semanticModel.SyntaxTree
                    && _semanticModel.GetConstantValue(list[i].Expression).HasValue && !_semanticModel.GetConversion(list[i].Expression).IsUserDefined
                || _semanticModel != null && list[i].SyntaxTree == _semanticModel.SyntaxTree
                    && _semanticModel.GetSymbolInfo(list[i].Expression).Symbol is ILocalSymbol or IParameterSymbol
                    // #1132: unless a later argument runs code first (`Use(x, new[] { Bump(ref x) }, c)`).
                    && !list.Skip(i + 1).Take(last - i).Any(later => later.RefKindKeyword.IsKind(SyntaxKind.None)
                        && later.Expression.DescendantNodesAndSelf().Any(RunsCode));
        }

        bool KeepsMeaningInTemp(ExpressionSyntax e)
        {
            if (_semanticModel == null || e.SyntaxTree != _semanticModel.SyntaxTree || _semanticModel.GetTypeInfo(e).Type == null)
                return false;
            var conversion = _semanticModel.GetConversion(e);
            return conversion.IsImplicit && !conversion.IsUserDefined
                && (conversion.IsIdentity || conversion.IsNumeric || conversion.IsReference || conversion.IsBoxing || conversion.IsNullable);
        }

        static bool RunsCode(SyntaxNode node) => node is InvocationExpressionSyntax or AssignmentExpressionSyntax
            or PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax or BaseObjectCreationExpressionSyntax
            or ArgumentSyntax { RefKindKeyword.RawKind: not (int)SyntaxKind.None };

        // #1132: a hoisted argument runs before the call's earlier arguments, so every
        // earlier argument that is not InPlace is bound first, in order.
        last = -1;
        for (var i = 0; i < args.Count; i++)
        {
            if (IsComplexArgument(args[i]) && args[i] is not LambdaExpressionNode)
                last = i;
        }
        // #943 (D1 RO-CALL-1, RO-ORD-1): a hoisted argument would run before the receiver and the
        // by-reference operand's own checks; a by-reference call with a hoist is preserved.
        if (last >= 0 && syntax is { } byReferenceList && byReferenceList.FirstOrDefault(a => !a.RefKindKeyword.IsKind(SyntaxKind.None)) is { } byReference)
            throw EscalateExpression(byReference, "conditional-expression-hoisting");
        for (var i = 0; i < args.Count; i++)
        {
            // A ref/out/in argument must stay storage, so an address it computes
            // (`in xs[I()]`) cannot move ahead of a hoisted later argument: preserve.
            // #943 (D1 RO-ORD-1): taking an element or member reference performs null, bounds and
            // covariance checks in place, so only a plain local or parameter may precede a hoist.
            if (i < last && syntax is { } refs && i < refs.Count && !refs[i].RefKindKeyword.IsKind(SyntaxKind.None)
                && !(refs[i].Expression is IdentifierNameSyntax plain && _semanticModel != null
                    && plain.SyntaxTree == _semanticModel.SyntaxTree
                    && _semanticModel.GetSymbolInfo(plain).Symbol is ILocalSymbol or IParameterSymbol))
                throw EscalateExpression(refs[i], "conditional-expression-hoisting");
            var hoist = IsComplexArgument(args[i]) || i < last && !InPlace(i);
            if (!hoist)
                continue;
            // #1132: an untyped temp drops the argument's target typing (a method group) or
            // moves a user-defined conversion after the later arguments: preserve instead.
            if (!IsComplexArgument(args[i]) && syntax is { } typed && i < typed.Count && !KeepsMeaningInTemp(typed[i].Expression))
                throw EscalateExpression(typed[i].Expression, "conditional-expression-hoisting");
            RequireNaturallyTypedBlockLambda(args[i]);
            var tempName = args[i] switch
            {
                NewExpressionNode newNode => _context.GenerateId("_new", newNode.TypeName),
                LambdaExpressionNode => _context.GenerateId("_lam"),
                ListCreationNode listNode => _context.GenerateId("_list", listNode.ElementType),
                DictionaryCreationNode => _context.GenerateId("_dict"),
                SetCreationNode setNode => _context.GenerateId("_set", setNode.ElementType),
                ConditionalExpressionNode when IsComplexArgument(args[i]) => _context.GenerateId("_tern"),
                _ => _context.GenerateId("_arg")
            };
            _pendingStatements.Add(new BindStatementNode(
                args[i].Span, tempName, null, false, args[i], new AttributeCollection()));
            args[i] = new ReferenceNode(args[i].Span, tempName);
        }
    }

    private bool IsComplexArgument(ExpressionNode arg) =>
        !(_conditionalRegionDepth > 0 && IsInlineConditionalExpression(arg))
        && (arg is NewExpressionNode || IsBlockLambda(arg)
                || arg is ListCreationNode or DictionaryCreationNode or SetCreationNode
            || arg is ConditionalExpressionNode cond
                && (ContainsComplexNode(cond.WhenTrue) || ContainsComplexNode(cond.WhenFalse)));

    private static bool ContainsComplexNode(ExpressionNode node)
    {
        return node is NewExpressionNode || IsBlockLambda(node)
            || node is ListCreationNode or DictionaryCreationNode or SetCreationNode
            || (node is ConditionalExpressionNode cond
                && (ContainsComplexNode(cond.WhenTrue) || ContainsComplexNode(cond.WhenFalse)));
    }

    /// <summary>
    /// Hoists complex expression nodes (§NEW with initializers, §LIST, §DICT, §LAM, etc.)
    /// to temp bindings when they would break inline expression contexts.
    /// </summary>
    private ExpressionNode HoistIfComplex(ExpressionNode node, TextSpan span)
    {
        if (_conditionalRegionDepth > 0 && IsInlineConditionalExpression(node))
            return node;
        if (node is NewExpressionNode newNode && (newNode.Initializers.Count > 0 || newNode.Arguments.Count > 0))
        {
            var tempName = _context.GenerateId("_new", newNode.TypeName);
            _pendingStatements.Add(new BindStatementNode(span, tempName, null, false, node, new AttributeCollection()));
            return new ReferenceNode(span, tempName);
        }
        if (node is ListCreationNode listNode)
        {
            var tempName = _context.GenerateId("_list", listNode.ElementType);
            _pendingStatements.Add(new BindStatementNode(span, tempName, null, false, node, new AttributeCollection()));
            return new ReferenceNode(span, tempName);
        }
        if (node is DictionaryCreationNode)
        {
            var tempName = _context.GenerateId("_dict");
            _pendingStatements.Add(new BindStatementNode(span, tempName, null, false, node, new AttributeCollection()));
            return new ReferenceNode(span, tempName);
        }
        if (IsBlockLambda(node))
        {
            RequireNaturallyTypedBlockLambda(node);
            var tempName = _context.GenerateId("_lam");
            _pendingStatements.Add(new BindStatementNode(span, tempName, null, false, node, new AttributeCollection()));
            return new ReferenceNode(span, tempName);
        }
        if (node is SetCreationNode setNode)
        {
            var tempName = _context.GenerateId("_set", setNode.ElementType);
            _pendingStatements.Add(new BindStatementNode(span, tempName, null, false, node, new AttributeCollection()));
            return new ReferenceNode(span, tempName);
        }
        return node;
    }

    /// <summary>
    /// Whether a constant pattern's operand is a name that binds to a type. C# parses a bare
    /// name in pattern position (`x is not IDisposable`) as a constant pattern and binds it as a
    /// type test, so lowering it to `!=` would compare against a type (CS0119).
    /// </summary>
    private bool ConstantPatternDenotesType(ConstantPatternSyntax constant)
    {
        if (constant.Expression is not (NameSyntax or MemberAccessExpressionSyntax)
            || _semanticModel == null || constant.SyntaxTree != _semanticModel.SyntaxTree)
            return false;
        var bound = _semanticModel.GetSymbolInfo(constant.Expression).Symbol;
        if (bound is ITypeSymbol)
            return true;
        if (bound != null)
            return false;
        // C# reads the name as a value first and as a type otherwise. When the pattern did not
        // bind (its subject's type is unresolved, say), ask whether the name denotes a type here.
        var asType = _semanticModel.GetSpeculativeSymbolInfo(constant.Expression.SpanStart,
            SyntaxFactory.ParseTypeName(constant.Expression.ToString()),
            SpeculativeBindingOption.BindAsTypeOrNamespace).Symbol;
        var asValue = _semanticModel.LookupSymbols(constant.Expression.SpanStart,
            name: (constant.Expression as SimpleNameSyntax)?.Identifier.ValueText);
        return asType is ITypeSymbol { TypeKind: not TypeKind.Error }
            && (constant.Expression is not SimpleNameSyntax
                || !asValue.Any(symbol => symbol is IFieldSymbol or ILocalSymbol or IParameterSymbol or IPropertySymbol));
    }

    /// <summary>
    /// The value a constant pattern compares against when it is lowered to `==`. A nested
    /// pattern whose name binds to a type is a type test, not an equality, so it is preserved.
    /// </summary>
    private ExpressionNode ConstantPatternValue(ConstantPatternSyntax constant)
    {
        if (ConstantPatternDenotesType(constant) || IsUnresolvedSimpleName(constant.Expression))
            throw EscalateExpression(constant, "complex-is-pattern");
        return ConvertExpression(constant.Expression);
    }

    /// <summary>
    /// A bare name that binds to nothing here (`IDisposable` in a file that relies on a
    /// project's implicit global usings). A value constant in pattern position is a local, a
    /// parameter or a qualified member, so an unresolved bare name is most likely a type: it is
    /// preserved rather than lowered to `==`.
    /// </summary>
    private bool IsUnresolvedSimpleName(ExpressionSyntax expression)
        => expression is IdentifierNameSyntax identifier
            && _semanticModel != null && identifier.SyntaxTree == _semanticModel.SyntaxTree
            && _semanticModel.GetSymbolInfo(identifier) is { Symbol: null, CandidateSymbols.Length: 0 }
            && _semanticModel.LookupSymbols(identifier.SpanStart, name: identifier.Identifier.ValueText).IsEmpty;

    /// <summary>
    /// A lambda with a statement body. Native syntax writes block lambdas only as a binding's
    /// initializer, so they are the one lambda shape that still needs a temp; an
    /// expression-bodied lambda is written in place wherever an expression may appear.
    /// </summary>
    private static bool IsBlockLambda(ExpressionNode node) => node is LambdaExpressionNode { ExpressionBody: null };

    /// <summary>
    /// A hoisted block lambda becomes an untyped <c>let</c>, which C# compiles only when the lambda
    /// has a natural delegate type. With a parameter whose type the semantic model could not
    /// infer it has none (CS8917), so the converter would write a file it cannot compile; the
    /// containing member is preserved instead.
    /// </summary>
    private void RequireNaturallyTypedBlockLambda(ExpressionNode node)
    {
        if (node is LambdaExpressionNode { ExpressionBody: null } lambda
            && lambda.Parameters.Any(parameter => parameter.TypeName == null)
            && _blockLambdaSyntax.TryGetValue(lambda, out var origin))
            throw EscalateExpression(origin, "untyped-block-lambda");
    }

    private static bool IsInlineConditionalExpression(ExpressionNode node) => node is
        NewExpressionNode { Initializers.Count: 0 } or
        ArrayCreationNode { Initializer.Count: > 0 } or
        LambdaExpressionNode;

    private static bool IsEmptyBlockLevelCollection(ExpressionNode? node)
    {
        return node switch
        {
            ListCreationNode list => list.Elements.Count == 0,
            DictionaryCreationNode dict => dict.Entries.Count == 0,
            SetCreationNode set => set.Elements.Count == 0,
            ArrayCreationNode arr => arr.Initializer.Count == 0,
            _ => false
        };
    }

    private static bool IsBlockLevelCollection(ExpressionNode? node)
    {
        // ListCreationNode, DictionaryCreationNode, SetCreationNode emit block-level
        // §LIST/§DICT/§SET that can't appear inline. ArrayCreationNode emits inline
        // §ARR{...} so it's OK as a property/field default.
        // #1132: §ARR2D has an inline form too (`§ARR2D{…} §ROW … §/ARR2D{…}`); it was
        // rewritten to an empty `§NEW{}` here.
        return node is ListCreationNode or DictionaryCreationNode or SetCreationNode;
    }

    /// <summary>
    /// #1541/#1595: a non-empty §LIST/§HSET converted from <c>new List&lt;T&gt; { … }</c> /
    /// <c>new HashSet&lt;T&gt; { … }</c> that passed <see cref="InitializerPreservationReason"/>.
    /// Its elements stay on one line, so the emitter can write it inline as
    /// <c>§LIST{id:T} e1 e2 §/LIST{id}</c>, which compiles to <c>new List&lt;T&gt;() { e1, e2 }</c>.
    /// </summary>
    private bool IsInlineCollection(ExpressionNode node) =>
        node is ListCreationNode { Elements.Count: > 0 } or SetCreationNode { Elements.Count: > 0 }
        && _collectionCreationSyntax.TryGetValue(node, out var syntax)
        && syntax is ObjectCreationExpressionSyntax creation
        && IsNativeCollectionCreation(creation);

    /// <summary>
    /// Converts a block-level collection (§LIST, §DICT, §SET) to an inline expression, so it can
    /// appear where a statement cannot: a field or property default, an argument, an initializer
    /// value, a foreach source. An empty collection becomes <c>§NEW{Type}</c>.
    /// #1541/#1595: a non-empty one used to become <c>§NEW{List&lt;T&gt;} §A e1 …</c>, passing the
    /// elements as constructor arguments (<c>new List&lt;int&gt;(5)</c> is an empty list with
    /// capacity 5) and dropping dictionary entries. Now a List/HashSet is written inline
    /// (<see cref="IsInlineCollection"/>) where <paramref name="allowInline"/>; any other
    /// non-empty collection is preserved verbatim as C# with the loss recorded.
    /// </summary>
    private ExpressionNode ConvertBlockLevelCollectionToNew(ExpressionNode node, string typeName, bool allowInline = true)
    {
        if (allowInline && IsInlineCollection(node))
        {
            ExpressionNode inline = node switch
            {
                ListCreationNode list => new ListCreationNode(list.Span, list.Id, list.Name, list.ElementType,
                    list.Elements, list.Attributes, list.ElementTypeSpan) { RenderInline = true },
                SetCreationNode set => new SetCreationNode(set.Span, set.Id, set.Name, set.ElementType,
                    set.Elements, set.Attributes, set.ElementTypeSpan) { RenderInline = true },
                _ => node
            };
            _collectionCreationSyntax[inline] = _collectionCreationSyntax[node];
            return inline;
        }

        var hasElements = node switch
        {
            ListCreationNode list => list.Elements.Count > 0,
            DictionaryCreationNode dict => dict.Entries.Count > 0,
            SetCreationNode set => set.Elements.Count > 0,
            _ => false
        };
        if (hasElements)
        {
            if (_collectionCreationSyntax.TryGetValue(node, out var syntax))
            {
                if (syntax is BaseObjectCreationExpressionSyntax creation)
                    return PreserveInitializer(creation, "collection-initializer-inline");
                throw EscalateExpression(syntax, "initializer-interop");
            }
            throw new InvalidOperationException(
                "A non-empty collection node reached an inline position without its source syntax (#1541).");
        }

        // Empty collections or unknown types — use property/field type, since the
        // collection's ElementType might be inferred as 'object'
        return new NewExpressionNode(
            node.Span, typeName, new List<string>(),
            new List<ExpressionNode>(), new List<ObjectInitializerAssignment>());
    }

    private IReadOnlyList<string?>? ExtractArgumentModifiers(InvocationExpressionSyntax invocation)
    {
        var arguments = invocation.ArgumentList.Arguments;
        // #943 (D1 RO-CALL-3, RO-LV-3, RO-NULL-4, RO-UNS-1): consult the callee. `ref` for an `in`
        // parameter becomes `§A{in}`; an omitted `in`, a method-generic out/in parameter, a
        // by-reference delegate, or a `this ref`/`this in` receiver is preserved.
        var method = _semanticModel != null && invocation.SyntaxTree == _semanticModel.SyntaxTree
                ? _semanticModel.GetSymbolInfo(invocation).Symbol as IMethodSymbol
                : null;
        if (method != null && (method.MethodKind == MethodKind.DelegateInvoke
                    && method.Parameters.Any(parameter => parameter.RefKind != RefKind.None)
                || method.ReducedFrom?.Parameters[0].RefKind is RefKind.Ref or RefKind.In or RefKind.RefReadOnlyParameter))
            throw EscalateExpression(invocation, "ref-parameter");
        var modifiers = arguments
            .Select(a =>
            {
                var parameter = method == null ? null : DetermineParameter(a, method);
                if (parameter?.RefKind is RefKind.In or RefKind.RefReadOnlyParameter && a.RefKindKeyword.IsKind(SyntaxKind.None)
                    || parameter?.OriginalDefinition.Type is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method }
                        && parameter.RefKind is not (RefKind.None or RefKind.Ref)
                    // An element of a non-array (Span<T>, an indexer) is not a variable Calor can pass.
                    || !a.RefKindKeyword.IsKind(SyntaxKind.None) && a.Expression is ElementAccessExpressionSyntax element
                        && _semanticModel!.GetTypeInfo(element.Expression).Type is not IArrayTypeSymbol
                    // An operand that runs code (`ref Get().X`, `ref a[Next()]`) would be hoisted ahead
                    // of earlier arguments, and a value-type receiver copied (RO-ORD-1, RO-COPY-1/2).
                    || !a.RefKindKeyword.IsKind(SyntaxKind.None) && a.Expression.DescendantNodesAndSelf().Any(node =>
                        node is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax
                            or AssignmentExpressionSyntax or PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax))
                    throw EscalateExpression(a, (parameter == null ? a.RefKindKeyword.ValueText // the parameter's own feature
                        : parameter.RefKind is RefKind.Out ? "out" : parameter.RefKind is RefKind.In ? "in" : "ref") + "-parameter");
                return a.RefKindKeyword.IsKind(SyntaxKind.None) ? null
                    : parameter?.RefKind == RefKind.In ? "in" : a.RefKindKeyword.ValueText;
            })
            .ToList();
        return modifiers.Any(m => m != null) ? modifiers : null;
    }

    /// <summary>
    /// Stages call-bearing IF conditions without splitting lazy operators.
    /// Conditions that declare locals must retain C# definite-assignment scope.
    /// </summary>
    private ExpressionNode HoistCallsFromCondition(ExpressionNode condition, bool canStage)
    {
        if (!canStage)
            return condition;

        if (condition is BinaryOperationNode { Operator: BinaryOperator.And or BinaryOperator.Or })
        {
            if (!ContainsConditionCall(condition))
                return condition;
            var name = _context.GenerateId("_pre", "condition");
            _pendingStatements.Add(new BindStatementNode(
                condition.Span, name, null, false, condition, new AttributeCollection()));
            return new ReferenceNode(condition.Span, name);
        }

        if (condition is CallExpressionNode call)
        {
            var tempName = _context.GenerateId("_pre", call.Target.Split('.').Last());
            _pendingStatements.Add(new BindStatementNode(
                call.Span, tempName, null, false, call, new AttributeCollection()));
            return new ReferenceNode(call.Span, tempName);
        }

        if (condition is BinaryOperationNode binOp)
        {
            var newLeft = HoistCallsFromCondition(binOp.Left, canStage);
            var newRight = HoistCallsFromCondition(binOp.Right, canStage);
            if (!ReferenceEquals(newLeft, binOp.Left) || !ReferenceEquals(newRight, binOp.Right))
            {
                return new BinaryOperationNode(binOp.Span, binOp.Operator, newLeft, newRight);
            }
        }

        if (condition is UnaryOperationNode unaryOp)
        {
            var newOperand = HoistCallsFromCondition(unaryOp.Operand, canStage);
            if (!ReferenceEquals(newOperand, unaryOp.Operand))
            {
                return new UnaryOperationNode(unaryOp.Span, unaryOp.Operator, newOperand);
            }
        }

        return condition;
    }

    private static bool ContainsConditionCall(AstNode node) =>
        node is CallExpressionNode || node is not LambdaExpressionNode &&
        Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node).Any(ContainsConditionCall);

    /// <summary>
    /// Checks if an expression contains nodes that emit section markers (§IDX, §C, §NEW, etc.)
    /// which cannot appear inside §L{...} header attributes.
    /// </summary>
    private static bool ContainsNestedMarker(ExpressionNode expr)
    {
        return expr is ArrayAccessNode
            or CallExpressionNode
            or NewExpressionNode
            or ArrayCreationNode
            or LambdaExpressionNode
            || (expr is BinaryOperationNode bin && (ContainsNestedMarker(bin.Left) || ContainsNestedMarker(bin.Right)))
            || (expr is UnaryOperationNode un && ContainsNestedMarker(un.Operand));
    }

    private string ConvertInvocationTarget(InvocationExpressionSyntax invocation)
    {
        var target = invocation.Expression.ToString().Replace("!", "");
        if (CanHoistInertEventArguments(invocation))
        {
            // C# reads the delegate before evaluating its arguments, even if another thread
            // replaces the event while the argument object is being allocated.
            target = _context.GenerateId("_receiver");
            _pendingStatements.Add(new BindStatementNode(
                GetTextSpan(invocation.Expression), target, null, false,
                ConvertExpression(invocation.Expression), new AttributeCollection()));
        }
        return target;
    }

    private ExpressionNode ConvertInvocationExpression(InvocationExpressionSyntax invocation)
    {
        var guardReceiver = NeedsObliviousInstanceCallReceiver(invocation);
        if (HasComputedCallTarget(invocation) || guardReceiver)
        {
            var callReceiver = invocation.Expression is MemberAccessExpressionSyntax access
                ? ConvertInPlace(access.Expression, always: true) : null;
            if (guardReceiver && invocation.Expression is MemberAccessExpressionSyntax guardedAccess)
                callReceiver = GuardNullReceiver(callReceiver!, GetTextSpan(guardedAccess.Expression));
            var targetExpression = invocation.Expression is MemberAccessExpressionSyntax member
                ? new FieldAccessNode(GetTextSpan(member),
                    callReceiver!, member.Name.Identifier.ValueText,
                    GetTextSpan(member.Name))
                : ConvertInPlace(invocation.Expression, always: true);
            var arguments = ConvertOrderedExpressions(
                invocation.ArgumentList.Arguments.Select(argument => argument.Expression), inPlace: true);
            return new ExpressionCallNode(GetTextSpan(invocation), targetExpression, arguments,
                invocation.ArgumentList.Arguments.Any(argument => argument.NameColon != null)
                    ? invocation.ArgumentList.Arguments.Select(argument => argument.NameColon?.Name.Identifier.ValueText).ToArray()
                    : null,
                ExtractArgumentModifiers(invocation),
                invocation.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax generic }
                    ? generic.TypeArgumentList.Arguments.Select(argument => TypeMapper.CSharpToCalor(argument.ToString())).ToArray()
                    : null);
        }
        var target = ConvertInvocationTarget(invocation);
        // nameof's operand is a name, not a value expression.
        if (target == "nameof" && invocation.ArgumentList.Arguments.Count == 1)
        {
            _context.RecordFeatureUsage("nameof");
            _context.IncrementConverted();
            var argText = invocation.ArgumentList.Arguments[0].Expression.ToString();
            if (argText.StartsWith("@"))
                argText = argText[1..];
            return new NameOfExpressionNode(GetTextSpan(invocation), argText);
        }
        // #1677 (Codex round 1): C# evaluates the receiver before the arguments, so it is
        // converted first and its hoists (`_chainNext = c.Next()`) come before the arguments'.
        // The safety net below reuses it instead of converting it again (a second conversion
        // repeated its hoists, such as a block lambda's bind).
        var convertedReceiver = invocation.Expression is MemberAccessExpressionSyntax receiverAccess
            ? ConvertExpression(receiverAccess.Expression)
            : null;
        var argumentMark = _pendingStatements.Count;
        var args = ConvertOrderedExpressions(invocation.ArgumentList.Arguments.Select(a => a.Expression),
            stageComplexArguments: true);

        // Hoist §NEW, §LAM, §ARR arguments to temp bindings — the parser cannot handle them nested inside §C
        HoistComplexArguments(args, invocation.ArgumentList.Arguments);
        if (invocation.Expression is MemberAccessExpressionSyntax receiver
            && (HoistsHaveEffects(argumentMark) || args.Any(EmitterMayHoist)))
        {
            RequireFixedEarlierOperand(receiver.Expression, convertedReceiver!,
                invocation.ArgumentList.Arguments.Select(a => a.Expression).ToArray());
        }

        var hasNamedArgs = invocation.ArgumentList.Arguments.Any(a => a.NameColon != null);
        var argNames = hasNamedArgs
            ? invocation.ArgumentList.Arguments
                .Select(a => a.NameColon?.Name.Identifier.ValueText)
                .ToList()
            : null;

        var argModifiers = ExtractArgumentModifiers(invocation);

        // Extract explicit generic type arguments from the invocation.
        // For member access like list.Cast<int>(), the Name is GenericNameSyntax.
        // For direct calls like GenericMethod<int>(), the expression itself is GenericNameSyntax.
        List<string>? typeArguments = null;
        if (invocation.Expression is MemberAccessExpressionSyntax ma && ma.Name is GenericNameSyntax genericMethodName)
        {
            typeArguments = genericMethodName.TypeArgumentList.Arguments
                .Select(a => TypeMapper.CSharpToCalor(a.ToString()))
                .ToList();
            // Rebuild target without the type arguments (e.g., "list.Cast" instead of "list.Cast<int>")
            target = ma.Expression + "." + genericMethodName.Identifier.Text;
        }
        else if (invocation.Expression is GenericNameSyntax directGenericName)
        {
            typeArguments = directGenericName.TypeArgumentList.Arguments
                .Select(a => TypeMapper.CSharpToCalor(a.ToString()))
                .ToList();
            target = directGenericName.Identifier.Text;
        }

        if (target is "string.Equals" or "String.Equals" or "System.String.Equals"
            && _semanticModel?.GetSymbolInfo(invocation).Symbol is IMethodSymbol { ReturnType.SpecialType: SpecialType.System_Boolean })
        {
            return new TypeOperationNode(GetTextSpan(invocation), TypeOp.Cast,
                new CallExpressionNode(GetTextSpan(invocation), target, args, argNames, argModifiers, typeArguments), "bool");
        }

        // Try to convert common string methods to native StringOperationNode
        if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
        {
            var methodName = memberAccess.Name.Identifier.Text;
            var targetExpr = convertedReceiver!;
            var targetStr = memberAccess.Expression.ToString();
            var span = GetTextSpan(invocation);

            if (!hasNamedArgs && IsStringBuilderReceiver(memberAccess.Expression))
            {
                var sbOp = TryGetStringBuilderOperation(methodName, targetExpr, args, span);
                if (sbOp != null)
                {
                    _context.RecordFeatureUsage("native-stringbuilder-op");
                    return sbOp;
                }
            }

            var stringOp = hasNamedArgs ? null : TryGetStringOperation(invocation, methodName, targetExpr, args, span);
            if (stringOp != null)
            {
                _context.RecordFeatureUsage("native-string-op");
                return stringOp;
            }

            // Handle cast-then-call pattern: ((SomeType)expr).Method()
            // Hoist the cast to a temp bind so the method call has a clean target.
            if (memberAccess.Expression is CastExpressionSyntax castExpr
                || (memberAccess.Expression is ParenthesizedExpressionSyntax parenExpr
                    && parenExpr.Expression is CastExpressionSyntax))
            {
                var castConverted = targetExpr; // already converted via ConvertExpression above
                var castTypeHint = ExtractCastTypeHint(memberAccess.Expression);
                var tempName = _context.GenerateId("_cast", castTypeHint);
                _pendingStatements.Add(new BindStatementNode(
                    span, tempName, null, false, castConverted, new AttributeCollection()));
                return new CallExpressionNode(span, $"{tempName}.{methodName}", args, argNames, argModifiers, typeArguments);
            }

            // Handle chained method calls (e.g., products.GroupBy(...).Select(...))
            // Hoist inner call to a temp bind so the outer call has a clean target.
            // The temp bind is added to _pendingStatements which ConvertBlock flushes
            // before the containing statement.
            // Loop conditions use ConvertLoopCondition to keep these binds inside each iteration.
            // NOTE: Native ops (string, StringBuilder, regex, char) above may already have
            // returned, so this only fires for non-native chains. Statement-level decomposition
            // in ConvertBlock uses WouldChainUseNativeOps to stay aligned — see its doc comment.
            if (memberAccess.Expression is InvocationExpressionSyntax innerInvocation)
            {
                _context.RecordFeatureUsage("linq-method");
                // #1677: targetExpr is this inner call, already converted (ConvertExpression on an
                // invocation is ConvertInvocationExpression). Converting it again ran its own
                // hoisted receivers twice: `() => c.Next().Next().Val()` called Next three times.
                var innerConverted = targetExpr;
                var innerMethodHint = ExtractInnerMethodName(innerInvocation);
                var tempName = _context.GenerateId("_chain", innerMethodHint);
                _pendingStatements.Add(new BindStatementNode(
                    span, tempName, null, false, innerConverted, new AttributeCollection()));
                return new CallExpressionNode(span, $"{tempName}.{methodName}", args, argNames, argModifiers, typeArguments);
            }

            // Handle indexer-then-call pattern: words[0].Method(...)
            // Hoist the element access to a temp bind so the method call has a clean target.
            if (memberAccess.Expression is ElementAccessExpressionSyntax)
            {
                // #1677 (Codex round 1): the receiver, already converted; converting it again ran
                // its hoists twice.
                var elementConverted = targetExpr;
                var tempName = _context.GenerateId("_elem");
                _pendingStatements.Add(new BindStatementNode(
                    span, tempName, null, false, elementConverted, new AttributeCollection()));
                return new CallExpressionNode(span, $"{tempName}.{methodName}", args, argNames, argModifiers, typeArguments);
            }

            // Handle new-then-call pattern: new Foo(...).Method(...)
            // Hoist the §NEW to a temp bind so the method call has a clean target.
            if (memberAccess.Expression is ObjectCreationExpressionSyntax
                || memberAccess.Expression is ImplicitObjectCreationExpressionSyntax)
            {
                var newConverted = targetExpr; // already converted via ConvertExpression above
                var newTypeHint = ExtractTypeHint(memberAccess.Expression);
                var tempName = _context.GenerateId("_new", newTypeHint);
                _pendingStatements.Add(new BindStatementNode(
                    span, tempName, null, false, newConverted, new AttributeCollection()));
                return new CallExpressionNode(span, $"{tempName}.{methodName}", args, argNames, argModifiers, typeArguments);
            }

            // Handle typeof-then-call pattern: typeof(T).Method(...)
            // Hoist the typeof to a temp bind so the method call has a clean target.
            if (memberAccess.Expression is TypeOfExpressionSyntax
                || (memberAccess.Expression is ParenthesizedExpressionSyntax pe
                    && pe.Expression is TypeOfExpressionSyntax))
            {
                var typeofConverted = targetExpr;
                var tempName = _context.GenerateId("_typeof");
                _pendingStatements.Add(new BindStatementNode(
                    span, tempName, null, false, typeofConverted, new AttributeCollection()));
                return new CallExpressionNode(span, $"{tempName}.{methodName}", args, argNames, argModifiers, typeArguments);
            }

            // Handle member access chains that contain indexers (e.g., boxes[0].Instance.Method())
            // The direct expression may be MemberAccessExpressionSyntax, but an indexer deeper in
            // the chain would produce [0] in the §C{} target string which the parser can't handle.
            if (memberAccess.Expression is MemberAccessExpressionSyntax && ContainsElementAccess(memberAccess.Expression))
            {
                var chainConverted = targetExpr;
                var tempName = _context.GenerateId("_idx");
                _pendingStatements.Add(new BindStatementNode(
                    span, tempName, null, false, chainConverted, new AttributeCollection()));
                return new CallExpressionNode(span, $"{tempName}.{methodName}", args, argNames, argModifiers, typeArguments);
            }

            // Handle conditional-access-then-call and other complex patterns
            // Fall through to use the raw target string for any remaining complex expression patterns
            if (memberAccess.Expression is not IdentifierNameSyntax
                && memberAccess.Expression is not MemberAccessExpressionSyntax
                && memberAccess.Expression is not ThisExpressionSyntax
                && memberAccess.Expression is not BaseExpressionSyntax
                && memberAccess.Expression is not PredefinedTypeSyntax
                && memberAccess.Expression is not GenericNameSyntax)
            {
                var complexConverted = targetExpr;
                var tempName = _context.GenerateId("_expr");
                _pendingStatements.Add(new BindStatementNode(
                    span, tempName, null, false, complexConverted, new AttributeCollection()));
                return new CallExpressionNode(span, $"{tempName}.{methodName}", args, argNames, argModifiers, typeArguments);
            }
        }

        // Check for static string methods like string.IsNullOrEmpty
        if (!hasNamedArgs && target.StartsWith("string.") && IsMetadataMember(invocation, "System.String"))
        {
            var methodName = target.Substring(7); // Remove "string." prefix
            var span = GetTextSpan(invocation);
            var staticStringOp = TryGetStaticStringOperation(methodName, args, span);
            if (staticStringOp != null)
            {
                _context.RecordFeatureUsage("native-string-op");
                return staticStringOp;
            }
        }

        // Check for static Regex methods like Regex.IsMatch
        if (!hasNamedArgs && IsMetadataMember(invocation, "System.Text.RegularExpressions.Regex")
            && (target.StartsWith("Regex.") || target.StartsWith("System.Text.RegularExpressions.Regex.")))
        {
            var methodName = target.Contains(".") ? target.Substring(target.LastIndexOf('.') + 1) : target;
            var span = GetTextSpan(invocation);
            var regexOp = TryGetRegexOperation(methodName, args, span);
            if (regexOp != null)
            {
                _context.RecordFeatureUsage("native-regex-op");
                return regexOp;
            }
        }

        // Check for static char methods like char.IsLetter
        if (!hasNamedArgs && IsMetadataMember(invocation, "System.Char")
            && (target.StartsWith("char.") || target.StartsWith("Char.")))
        {
            var methodName = target.Substring(target.IndexOf('.') + 1);
            var span = GetTextSpan(invocation);
            var charOp = TryGetStaticCharOperation(methodName, args, span);
            if (charOp != null)
            {
                _context.RecordFeatureUsage("native-char-op");
                return charOp;
            }
        }

        // Track Parallel.For/ForEach/Invoke usage
        if (target.StartsWith("Parallel.") || target.StartsWith("System.Threading.Tasks.Parallel."))
        {
            _context.RecordFeatureUsage("parallel");
        }

        // Track PLINQ .AsParallel() usage
        if (target.EndsWith(".AsParallel") || target.EndsWith(".AsOrdered") || target.EndsWith(".AsUnordered")
            || target.EndsWith(".WithDegreeOfParallelism") || target.EndsWith(".WithCancellation"))
        {
            _context.RecordFeatureUsage("plinq");
        }

        // Safety net: if the target still contains characters that ParseValue() can't handle,
        // hoist the entire member access chain to a temp binding.
        if (target.Contains('[') || target.Contains('(') || target.Contains('"'))
        {
            if (invocation.Expression is MemberAccessExpressionSyntax finalMa)
            {
                var finalMethodName = finalMa.Name.Identifier.Text;
                var finalConverted = convertedReceiver ?? ConvertExpression(finalMa.Expression);
                var tempName = _context.GenerateId("_expr");
                _pendingStatements.Add(new BindStatementNode(
                    GetTextSpan(invocation), tempName, null, false, finalConverted, new AttributeCollection()));
                return new CallExpressionNode(GetTextSpan(invocation), $"{tempName}.{finalMethodName}", args, argNames, argModifiers, typeArguments);
            }
        }

        return new CallExpressionNode(GetTextSpan(invocation), target, args, argNames, argModifiers, typeArguments);
    }

    private bool NeedsObliviousInstanceCallReceiver(InvocationExpressionSyntax invocation)
        => invocation.ArgumentList.Arguments.Count == 0
            && invocation.Expression is MemberAccessExpressionSyntax member
            && NeedsObliviousReceiverGuard(member.Expression)
            && _semanticModel!.GetSymbolInfo(invocation).Symbol is IMethodSymbol
                { IsStatic: false, ReducedFrom: null, Parameters.Length: 0 };

    private bool NeedsObliviousReceiverGuard(ExpressionSyntax receiver)
        => PreserveObliviousDeclarations
            && _context.Fidelity == ConversionFidelity.Lossy
            && _context.Mode == ConversionMode.Interop
            && _semanticModel is { } model
            && receiver.SyntaxTree == model.SyntaxTree
            && model.GetTypeInfo(receiver) is
                { Type.IsReferenceType: true, Nullability.FlowState: not NullableFlowState.NotNull };

    private static ExpressionNode GuardNullReceiver(ExpressionNode receiver, TextSpan span)
        => new NullCoalesceNode(span, receiver,
            new ThrowExpressionNode(span, new ReferenceNode(span, "null")));

    private bool HasComputedCallTarget(InvocationExpressionSyntax invocation)
    {
        if (invocation.Ancestors().Any(node => node is AssignmentExpressionSyntax
            || node is ForStatementSyntax loop && !loop.Statement.Span.Contains(invocation.Span)))
            return false;
        if (invocation.Expression is MemberAccessExpressionSyntax member)
            return !WouldChainUseNativeOps(invocation)
                && member.Expression.DescendantNodesAndSelf(node => node is not AnonymousFunctionExpressionSyntax)
                    .Any(node => node is InvocationExpressionSyntax or ElementAccessExpressionSyntax
                        or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax
                        or CastExpressionSyntax or ConditionalExpressionSyntax
                        || node is MemberAccessExpressionSyntax valueMember
                            && _semanticModel?.GetSymbolInfo(valueMember).Symbol is IPropertySymbol or IFieldSymbol);
        return invocation.Expression is not (IdentifierNameSyntax or GenericNameSyntax);
    }

    private bool IsMetadataMember(ExpressionSyntax expression, string metadataName)
        => _semanticModel != null && expression.SyntaxTree == _semanticModel.SyntaxTree
            && _semanticModel.GetSymbolInfo(expression).Symbol is { } member
            && member is IMethodSymbol or IFieldSymbol
            && member.ContainingType.DeclaringSyntaxReferences.Length == 0
            && SymbolEqualityComparer.Default.Equals(member.ContainingType,
                _semanticModel.Compilation.GetTypeByMetadataName(metadataName));

    private StringOperationNode? TryGetRegexOperation(
        string methodName,
        List<ExpressionNode> args,
        TextSpan span)
    {
        return methodName switch
        {
            "IsMatch" when args.Count == 2 => new StringOperationNode(span, StringOp.RegexTest, args),
            "Match" when args.Count == 2 => new StringOperationNode(span, StringOp.RegexMatch, args),
            "Replace" when args.Count == 3 => new StringOperationNode(span, StringOp.RegexReplace, args),
            "Split" when args.Count == 2 => new StringOperationNode(span, StringOp.RegexSplit, args),
            _ => null
        };
    }

    private CharOperationNode? TryGetStaticCharOperation(
        string methodName,
        List<ExpressionNode> args,
        TextSpan span)
    {
        if (args.Count != 1) return null;

        return methodName switch
        {
            "IsLetter" => new CharOperationNode(span, CharOp.IsLetter, args),
            "IsDigit" => new CharOperationNode(span, CharOp.IsDigit, args),
            "IsWhiteSpace" => new CharOperationNode(span, CharOp.IsWhiteSpace, args),
            "IsUpper" => new CharOperationNode(span, CharOp.IsUpper, args),
            "IsLower" => new CharOperationNode(span, CharOp.IsLower, args),
            "ToUpper" => new CharOperationNode(span, CharOp.ToUpperChar, args),
            "ToLower" => new CharOperationNode(span, CharOp.ToLowerChar, args),
            _ => null
        };
    }

    private StringBuilderOperationNode? TryGetStringBuilderOperation(
        string methodName,
        ExpressionNode target,
        List<ExpressionNode> args,
        TextSpan span)
    {
        // Build argument list with target as first argument
        var allArgs = new List<ExpressionNode> { target };
        allArgs.AddRange(args);

        return methodName switch
        {
            "Append" when args.Count == 1 => new StringBuilderOperationNode(span, StringBuilderOp.Append, allArgs),
            "AppendLine" when args.Count == 1 => new StringBuilderOperationNode(span, StringBuilderOp.AppendLine, allArgs),
            "Insert" when args.Count == 2 => new StringBuilderOperationNode(span, StringBuilderOp.Insert, allArgs),
            "Remove" when args.Count == 2 => new StringBuilderOperationNode(span, StringBuilderOp.Remove, allArgs),
            "Clear" when args.Count == 0 => new StringBuilderOperationNode(span, StringBuilderOp.Clear, new[] { target }),
            "ToString" when args.Count == 0 => new StringBuilderOperationNode(span, StringBuilderOp.ToString, new[] { target }),
            _ => null
        };
    }

    private StringOperationNode? TryGetStringOperation(
        InvocationExpressionSyntax invocation,
        string methodName,
        ExpressionNode target,
        List<ExpressionNode> args,
        TextSpan span)
    {
        if (!CanUseNativeStringOperation(invocation))
            return null;

        // Build argument list with target as first argument (excluding StringComparison arg)
        var allArgs = new List<ExpressionNode> { target };

        // Check for StringComparison overloads
        StringComparisonMode? comparisonMode = null;
        var regularArgs = args;
        if (args.Count >= 1)
        {
            // Check if last arg is a StringComparison enum
            var lastArg = args[^1];
            // Handle StringComparison as ReferenceNode or FieldAccessNode
            string? comparisonName = lastArg switch
            {
                ReferenceNode refNode when refNode.Name.StartsWith("StringComparison.") => refNode.Name,
                FieldAccessNode fieldAccess when fieldAccess.FieldName is "Ordinal" or "OrdinalIgnoreCase"
                    or "InvariantCulture" or "InvariantCultureIgnoreCase" =>
                    $"StringComparison.{fieldAccess.FieldName}",
                _ => null
            };

            if (comparisonName != null)
            {
                var comparisonSyntax = invocation.ArgumentList.Arguments[^1].Expression;
                if (_semanticModel?.GetSymbolInfo(comparisonSyntax).Symbol is not IFieldSymbol field
                    || field.DeclaringSyntaxReferences.Length != 0
                    || !SymbolEqualityComparer.Default.Equals(field.ContainingType,
                        _semanticModel.Compilation.GetTypeByMetadataName("System.StringComparison")))
                    return null;

                comparisonMode = ParseStringComparisonFromRef(comparisonName);
                if (comparisonMode != null)
                {
                    regularArgs = args.Take(args.Count - 1).ToList();
                }
            }
        }

        allArgs.AddRange(regularArgs);

        // Don't convert collection methods to string operations
        if (target is ListCreationNode or SetCreationNode or DictionaryCreationNode
            or ArrayCreationNode or NewExpressionNode)
            return null;

        return methodName switch
        {
            // Query operations (with optional comparison mode)
            "Contains" when regularArgs.Count == 1 => new StringOperationNode(span, StringOp.Contains, allArgs, comparisonMode),
            "StartsWith" when regularArgs.Count == 1 => new StringOperationNode(span, StringOp.StartsWith, allArgs, comparisonMode),
            "EndsWith" when regularArgs.Count == 1 => new StringOperationNode(span, StringOp.EndsWith, allArgs, comparisonMode),
            "IndexOf" when regularArgs.Count == 1 => new StringOperationNode(span, StringOp.IndexOf, allArgs, comparisonMode),
            "Equals" when regularArgs.Count == 1 => new StringOperationNode(span, StringOp.Equals, allArgs, comparisonMode),

            // Transform operations
            "Substring" when args.Count == 1 => new StringOperationNode(span, StringOp.SubstringFrom, allArgs),
            "Substring" when args.Count == 2 => new StringOperationNode(span, StringOp.Substring, allArgs),
            "Replace" when args.Count == 2 => new StringOperationNode(span, StringOp.Replace, allArgs),
            "ToUpper" when args.Count == 0 => new StringOperationNode(span, StringOp.ToUpper, new[] { target }),
            "ToLower" when args.Count == 0 => new StringOperationNode(span, StringOp.ToLower, new[] { target }),
            "Trim" when args.Count == 0 => new StringOperationNode(span, StringOp.Trim, new[] { target }),
            "TrimStart" when args.Count == 0 => new StringOperationNode(span, StringOp.TrimStart, new[] { target }),
            "TrimEnd" when args.Count == 0 => new StringOperationNode(span, StringOp.TrimEnd, new[] { target }),
            "PadLeft" when args.Count >= 1 => new StringOperationNode(span, StringOp.PadLeft, allArgs),
            "PadRight" when args.Count >= 1 => new StringOperationNode(span, StringOp.PadRight, allArgs),
            "Split" when args.Count == 1 => new StringOperationNode(span, StringOp.Split, allArgs),
            "ToString" when args.Count == 0 => new StringOperationNode(span, StringOp.ToString, new[] { target }),

            _ => null
        };
    }

    private StringComparisonMode? ParseStringComparisonFromRef(string refName)
    {
        return refName switch
        {
            "StringComparison.Ordinal" => StringComparisonMode.Ordinal,
            "StringComparison.OrdinalIgnoreCase" => StringComparisonMode.IgnoreCase,
            "StringComparison.InvariantCulture" => StringComparisonMode.Invariant,
            "StringComparison.InvariantCultureIgnoreCase" => StringComparisonMode.InvariantIgnoreCase,
            // CurrentCulture variants are not supported - return null to skip native conversion
            _ => null
        };
    }

    private StringOperationNode? TryGetStaticStringOperation(
        string methodName,
        List<ExpressionNode> args,
        TextSpan span)
    {
        return methodName switch
        {
            "IsNullOrEmpty" when args.Count == 1 => new StringOperationNode(span, StringOp.IsNullOrEmpty, args),
            "IsNullOrWhiteSpace" when args.Count == 1 => new StringOperationNode(span, StringOp.IsNullOrWhiteSpace, args),
            "Join" when args.Count == 2 => new StringOperationNode(span, StringOp.Join, args),
            "Concat" when args.Count >= 2 => new StringOperationNode(span, StringOp.Concat, args),
            "Format" when args.Count >= 2 => new StringOperationNode(span, StringOp.Format, args),
            _ => null
        };
    }

    private ExpressionNode ConvertMemberAccessExpression(MemberAccessExpressionSyntax memberAccess)
    {
        var target = ConvertExpression(memberAccess.Expression);
        // Convert block-level collections to inline for member access targets
        // (e.g., new List<int>{1,2,3}.Count → inline §NEW.Count)
        if (IsBlockLevelCollection(target))
            target = ConvertBlockLevelCollectionToNew(target, ExtractTypeHint(memberAccess.Expression), allowInline: false);
        // Use ValueText to strip @ prefix from verbatim identifiers (e.g., @decimal → decimal)
        var memberName = memberAccess.Name.Identifier.ValueText;
        var span = GetTextSpan(memberAccess);

        if (NeedsObliviousReceiverGuard(memberAccess.Expression)
            && _semanticModel!.GetSymbolInfo(memberAccess).Symbol is IPropertySymbol
                { IsStatic: false, IsIndexer: false })
        {
            // Keep the CLR null-receiver exception without inventing a non-null source contract.
            // Property receivers have no arguments whose evaluation would precede that exception.
            target = GuardNullReceiver(target, span);
        }

        // Convert string.Empty and System.String.Empty to empty string literal ""
        if (memberName == "Empty")
        {
            var targetStr = memberAccess.Expression.ToString();
            if (targetStr is "string" or "String" or "System.String"
                && IsMetadataMember(memberAccess, "System.String"))
            {
                return new StringLiteralNode(span, "");
            }
        }

        // Handle generic static member access: GenericType<T>.Member → GenericType<T>.Member
        // e.g., EqualityComparer<int>.Default, Array.Empty<string>()
        if (memberAccess.Expression is GenericNameSyntax genericName)
        {
            var typeName = genericName.Identifier.Text;
            var typeArgs = string.Join(", ", genericName.TypeArgumentList.Arguments.Select(a => TypeMapper.CSharpToCalor(a.ToString())));
            return new ReferenceNode(span, $"{typeName}<{typeArgs}>.{memberName}");
        }

        // Convert primitive type static members (int.MaxValue, byte.MinValue, etc.)
        if (memberName is "MaxValue" or "MinValue" && memberAccess.Expression is PredefinedTypeSyntax predefinedType)
        {
            var keyword = predefinedType.Keyword.Text;
            switch (keyword)
            {
                case "int" when memberName == "MaxValue":
                    return new IntLiteralNode(span, int.MaxValue);
                case "int" when memberName == "MinValue":
                    return new IntLiteralNode(span, int.MinValue);
                case "byte" when memberName == "MaxValue":
                    return new TypeOperationNode(span, TypeOp.Cast, new IntLiteralNode(span, byte.MaxValue), "u8");
                case "byte" when memberName == "MinValue":
                    return new TypeOperationNode(span, TypeOp.Cast, new IntLiteralNode(span, byte.MinValue), "u8");
                case "short" when memberName == "MaxValue":
                    return new TypeOperationNode(span, TypeOp.Cast, new IntLiteralNode(span, short.MaxValue), "i16");
                case "short" when memberName == "MinValue":
                    return new TypeOperationNode(span, TypeOp.Cast, new IntLiteralNode(span, short.MinValue), "i16");
                default:
                    // For long, float, double, etc. — pass through as reference
                    return new ReferenceNode(span, $"{keyword}.{memberName}");
            }
        }

        var lengthReceiverType = memberName == "Length"
            ? _semanticModel?.GetTypeInfo(memberAccess.Expression).Type : null;
        // A missing project context cannot certify a new property lowering.
        // Keep the previous executable form, not a claim about its receiver type.
        if (memberName == "Length"
            && (lengthReceiverType?.SpecialType == SpecialType.System_String
                || lengthReceiverType is { } unresolvedLengthReceiver
                    && ContainsUnnamedErrorType(unresolvedLengthReceiver)))
        {
            _context.RecordFeatureUsage("native-string-op");
            return new StringOperationNode(span, StringOp.Length, new[] { target });
        }

        return new FieldAccessNode(span, target, memberName);
    }

    private ExpressionNode ConvertObjectCreation(ObjectCreationExpressionSyntax objCreation) =>
        WithoutHoistedInitializerValues(objCreation, () => ConvertObjectCreationCore(objCreation));

    /// <summary>
    /// #1524/#1541: an initializer converted natively must not leave statements to run before the
    /// enclosing statement. They would run ahead of the constructor and of earlier values, or, in a
    /// field default, nowhere near it. Such a creation is preserved verbatim instead.
    /// </summary>
    private ExpressionNode WithoutHoistedInitializerValues(BaseObjectCreationExpressionSyntax creation, Func<ExpressionNode> convert)
    {
        var pendingMark = _pendingStatements.Count;
        var converted = convert();
        if (creation.Initializer is { Expressions.Count: > 0 } && converted is not RawCSharpExpressionNode
            && _pendingStatements.Count > pendingMark)
        {
            _pendingStatements.RemoveRange(pendingMark, _pendingStatements.Count - pendingMark);
            return PreserveInitializer(creation, "hoisted-initializer-value");
        }
        return converted;
    }

    private ExpressionNode ConvertObjectCreationCore(ObjectCreationExpressionSyntax objCreation)
    {
        if (objCreation.ArgumentList?.Arguments.Any(argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None)) == true)
            throw EscalateExpression(objCreation, "ref-parameter");
        var typeName = objCreation.Type.ToString();
        var typeArgs = new List<string>();

        // §DICT represents Dictionary.Add and emits a statement-level binding.
        // Keep other contexts inline: hoisting can change exception timing, and
        // escalating fields to member interop can reorder type initialization.
        var simpleDictionary = objCreation.Type is GenericNameSyntax dictionaryName
            && dictionaryName.Identifier.ValueText == "Dictionary"
            && dictionaryName.TypeArgumentList.Arguments.Count == 2
            && _semanticModel?.GetTypeInfo(objCreation).Type is INamedTypeSymbol dictionaryType
            && dictionaryType.ContainingNamespace.ToDisplayString() == "System.Collections.Generic"
            && (objCreation.Parent is ReturnStatementSyntax
                || objCreation.Parent is EqualsValueClauseSyntax
                {
                    Parent: VariableDeclaratorSyntax
                    {
                        Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax }
                    } local
                }
                && _semanticModel.GetDeclaredSymbol(local) is ILocalSymbol localSymbol
                && SymbolEqualityComparer.Default.Equals(localSymbol.Type, dictionaryType)
                || objCreation.Parent is AssignmentExpressionSyntax
                {
                    Left: IdentifierNameSyntax,
                    Parent: ExpressionStatementSyntax
                } localAssignment
                && localAssignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                && _semanticModel.GetSymbolInfo(localAssignment.Left).Symbol is ILocalSymbol)
            && objCreation.ArgumentList?.Arguments.Count is not > 0
            && objCreation.Initializer?.Expressions.All(expr =>
                expr is InitializerExpressionSyntax entry
                && entry.Expressions.Count == 2
                && entry.Expressions.All(value => value is LiteralExpressionSyntax || IsCallOnlyValue(value))) == true;
        var collectionName = objCreation.Type switch
        {
            GenericNameSyntax generic => generic.Identifier.ValueText,
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            _ => typeName
        };
        if (!simpleDictionary && objCreation.Initializer?.Expressions.Count > 0
            && (IsDictionaryType(collectionName)
                || HasDictionaryInitializerOperations(objCreation.Initializer)))
            return PreserveDictionaryInitializer(objCreation);
        if (!simpleDictionary && InitializerPreservationReason(objCreation) is { } preservationReason)
            return PreserveInitializer(objCreation, preservationReason);

        if (objCreation.Type is GenericNameSyntax genericName)
        {
            typeName = genericName.Identifier.Text;
            typeArgs = genericName.TypeArgumentList.Arguments
                .Select(a => TypeMapper.CSharpToCalor(a.ToString()))
                .ToList();

            // Check for collection types and convert to appropriate nodes
            // Skip collection-specific converters when constructor args are present,
            // as they only handle initializer elements and would drop the arguments.
            var hasCtorArgs = objCreation.ArgumentList?.Arguments.Count > 0;

            // Only convert to block-level collection nodes if there ARE initializer elements.
            // Empty collections (new List<T>(), new HashSet<T>()) should stay as §NEW for inline use.
            var hasInitializer = objCreation.Initializer?.Expressions.Count > 0;
            if (typeName == "List" && typeArgs.Count == 1 && !hasCtorArgs && hasInitializer == true)
            {
                return ConvertListCreation(objCreation, typeArgs[0]);
            }
            else if (simpleDictionary && hasInitializer == true)
            {
                return ConvertDictionaryCreation(objCreation, typeArgs[0], typeArgs[1]);
            }
            else if (typeName == "HashSet" && typeArgs.Count == 1 && !hasCtorArgs && hasInitializer == true)
            {
                return ConvertHashSetCreation(objCreation, typeArgs[0]);
            }
        }

        var args = ConvertOrderedExpressions(objCreation.ArgumentList?.Arguments.Select(a => a.Expression) ?? [],
            stageComplexArguments: true);
        for (var index = 0; index < args.Count; index++)
        {
            if (IsBlockLevelCollection(args[index]))
            {
                args[index] = ConvertBlockLevelCollectionToNew(args[index],
                    ExtractTypeHint(objCreation.ArgumentList!.Arguments[index].Expression));
            }
        }

        // Hoist §NEW arguments to temp bindings — parser cannot handle §NEW nested inside §NEW
        HoistComplexArguments(args, objCreation.ArgumentList?.Arguments);

        // Convert StringBuilder to native operations. #1524: §NEW keeps an object initializer
        // (`new StringBuilder { Capacity = 64 }`); the native sb-new form has no place for it.
        if ((typeName == "StringBuilder" || typeName == "System.Text.StringBuilder")
            && IsMetadataMember(objCreation, "System.Text.StringBuilder")
            && objCreation.ArgumentList?.Arguments.Any(argument => argument.NameColon != null) != true
            && objCreation.Initializer is not { Expressions.Count: > 0 })
        {
            _context.RecordFeatureUsage("native-stringbuilder-op");
            return new StringBuilderOperationNode(GetTextSpan(objCreation), StringBuilderOp.New, args);
        }

        // Handle object initializer
        var initializers = new List<ObjectInitializerAssignment>();
        if (objCreation.Initializer != null)
        {
            _context.RecordFeatureUsage("object-initializer");
            foreach (var expr in objCreation.Initializer.Expressions)
            {
                if (expr is AssignmentExpressionSyntax assignment)
                {
                    // Use ValueText to strip @ prefix from verbatim identifiers (e.g., @public → public)
                    var propName = assignment.Left is IdentifierNameSyntax idName
                        ? idName.Identifier.ValueText
                        : assignment.Left.ToString();
                    ExpressionNode value;
                    // Handle nested collection initializers: Prop = { item1, item2 }
                    if (assignment.Right is InitializerExpressionSyntax nestedInit)
                    {
                        value = ConvertInitializerExpression(nestedInit);
                        // Hoist collection to temp var since §LIST/§ARR can't appear inline in §NEW
                        value = HoistIfComplex(value, GetTextSpan(assignment));
                    }
                    else
                    {
                        value = ConvertExpression(assignment.Right);
                        // #1524: a collection value stays in place (inline §LIST/§HSET, or C#). A
                        // hoisted one ran before the constructor and the earlier values.
                        if (IsBlockLevelCollection(value))
                            value = ConvertBlockLevelCollectionToNew(value, ExtractTypeHint(assignment.Right));
                    }
                    initializers.Add(new ObjectInitializerAssignment(propName, value));
                }
                else
                {
                    // Non-assignment expressions in initializer (e.g., collection add: { item1, item2 })
                    // Convert and add as unnamed initializer entry
                    var value = ConvertExpression(expr);
                    initializers.Add(new ObjectInitializerAssignment($"_item{initializers.Count}", value));
                }
            }
        }

        var argumentNames = objCreation.ArgumentList?.Arguments.Any(argument => argument.NameColon != null) == true
            ? objCreation.ArgumentList.Arguments.Select(argument => argument.NameColon?.Name.Identifier.ValueText).ToArray()
            : null;
        return new NewExpressionNode(GetTextSpan(objCreation), typeName, typeArgs, args, initializers,
            argumentNames: argumentNames);
    }

    private ExpressionNode ConvertAnonymousObjectCreation(AnonymousObjectCreationExpressionSyntax anonObj)
    {
        _context.RecordFeatureUsage("anonymous-type");
        if (ContainsInitializerCreation(anonObj))
            return PreserveInitializerContainer(anonObj, "anonymous-object");
        var initializers = new List<ObjectInitializerAssignment>();

        var values = ConvertOrderedExpressions(anonObj.Initializers.Select(init => init.Expression));
        for (var index = 0; index < anonObj.Initializers.Count; index++)
        {
            var init = anonObj.Initializers[index];
            // Use explicit name if present; otherwise infer from the last simple identifier.
            // Complex expressions (indexers, invocations) get a generated safe name.
            var name = init.NameEquals?.Name.Identifier.ValueText
                ?? (init.Expression is IdentifierNameSyntax id ? id.Identifier.ValueText
                    : init.Expression is MemberAccessExpressionSyntax m ? m.Name.Identifier.ValueText
                    : $"_prop{_context.GenerateId("p")}");
            var value = values[index];
            // #1541: a collection value stays in place (inline §LIST/§HSET, or C#). Hoisting it
            // ahead of the statement ran it before the earlier members' values.
            if (IsBlockLevelCollection(value))
                value = ConvertBlockLevelCollectionToNew(value, ExtractTypeHint(init.Expression));
            initializers.Add(new ObjectInitializerAssignment(name, value));
        }

        return new AnonymousObjectCreationNode(GetTextSpan(anonObj), initializers);
    }

    /// <summary>
    /// Desugars LINQ query syntax to equivalent method chain calls using proper AST nodes.
    /// from x in collection where cond select proj → collection.Where(x => cond).Select(x => proj)
    /// </summary>
    private ExpressionNode ConvertQueryExpression(QueryExpressionSyntax query)
    {
        _context.RecordFeatureUsage("linq-query");
        var span = GetTextSpan(query);
        var sourceType = _semanticModel?.GetTypeInfo(query.FromClause.Expression).Type;
        var simpleJoinSelect = query.Body.Clauses.Count == 1
            && query.Body.Clauses[0] is JoinClauseSyntax { Into: null } join
            && query.Body.SelectOrGroup is SelectClauseSyntax select
            && query.Body.Continuation == null
            && !new[] { join.LeftExpression, join.RightExpression, select.Expression }
                .SelectMany(expression => expression.DescendantNodesAndSelf())
                .Any(node => node is InvocationExpressionSyntax);
        if (query.FromClause.Type != null
            || sourceType?.Name == "IQueryable"
            || sourceType?.AllInterfaces.Any(type => type.Name == "IQueryable") == true
            || query.FromClause.Expression is InvocationExpressionSyntax
                && (sourceType == null || sourceType.TypeKind == TypeKind.Error)
            || query.Body.DescendantNodesAndSelf().Any(node =>
                node is LetClauseSyntax or FromClauseSyntax
                || node is JoinClauseSyntax && !simpleJoinSelect
                || node is QueryContinuationSyntax continuation
                    && (continuation.Body.Clauses.Count > 0
                        || continuation.Body.SelectOrGroup is not SelectClauseSyntax
                            { Expression: IdentifierNameSyntax selected }
                        || selected.Identifier.ValueText != continuation.Identifier.ValueText)))
        {
            throw EscalateExpression(query, "linq-query", preserveMember: true);
        }

        // Start with the from clause's collection
        var rangeVar = query.FromClause.Identifier.Text;
        var currentExpr = ConvertExpression(query.FromClause.Expression);

        var body = query.Body;
        string? continuationReceiverType = null;
        while (body != null)
        {
            // Process body clauses (where, orderby, let, join, additional from)
            // Track the last join variable so we can fold the select into the join's result selector
            string? lastJoinVar = null;
            foreach (var clause in body.Clauses)
            {
                lastJoinVar = null; // Reset — only set if the LAST clause is a join

                switch (clause)
                {
                    case WhereClauseSyntax whereClause:
                    {
                        var lambda = ConvertLinqLambda(span, rangeVar, whereClause.Condition);
                        currentExpr = MakeChainedCall(span, currentExpr, "Where", new ExpressionNode[] { lambda });
                        break;
                    }
                    case OrderByClauseSyntax orderByClause:
                    {
                        var isFirst = true;
                        foreach (var ordering in orderByClause.Orderings)
                        {
                            var isDescending = ordering.AscendingOrDescendingKeyword.IsKind(SyntaxKind.DescendingKeyword);

                            string methodName;
                            if (isFirst)
                                methodName = isDescending ? "OrderByDescending" : "OrderBy";
                            else
                                methodName = isDescending ? "ThenByDescending" : "ThenBy";

                            var lambda = ConvertLinqLambda(span, rangeVar, ordering.Expression);
                            currentExpr = MakeChainedCall(span, currentExpr, methodName, new ExpressionNode[] { lambda });
                            isFirst = false;
                        }
                        break;
                    }
                    case LetClauseSyntax letClause:
                    {
                        // let v = expr → .Select(x => new { x, v = expr })
                        var letVar = letClause.Identifier.Text;
                        var letExpr = ConvertExpression(letClause.Expression);
                        var anonObj = new AnonymousObjectCreationNode(span, new List<ObjectInitializerAssignment>
                        {
                            new ObjectInitializerAssignment(rangeVar, new ReferenceNode(span, rangeVar, isVerbatim: true)),
                            new ObjectInitializerAssignment(letVar, letExpr)
                        });
                        var lambda = MakeLinqLambda(span, rangeVar, anonObj);
                        currentExpr = MakeChainedCall(span, currentExpr, "Select", new ExpressionNode[] { lambda });
                        // After let, the range variable becomes the anonymous type
                        // but for simplicity we keep the same range var name
                        break;
                    }
                    case JoinClauseSyntax joinClause:
                    {
                        var joinVar = joinClause.Identifier.Text;
                        var joinMark = _pendingStatements.Count;
                        var joinCollection = ConvertExpression(joinClause.InExpression);
                        if (HoistsHaveEffects(joinMark) || EmitterMayHoist(joinCollection))
                            throw EscalateExpression(query, "linq-query");
                        var leftKey = ConvertExpression(joinClause.LeftExpression);
                        var rightKey = ConvertExpression(joinClause.RightExpression);
                        // Default result selector: anonymous object with both range vars.
                        // This will be replaced if a select clause immediately follows.
                        var resultProjection = new AnonymousObjectCreationNode(span, new List<ObjectInitializerAssignment>
                        {
                            new ObjectInitializerAssignment(rangeVar, new ReferenceNode(span, rangeVar, isVerbatim: true)),
                            new ObjectInitializerAssignment(joinVar, new ReferenceNode(span, joinVar, isVerbatim: true))
                        });

                        var outerKeyLambda = MakeLinqLambda(span, rangeVar, leftKey);
                        var innerKeyLambda = MakeLinqLambda(span, joinVar, rightKey);
                        var resultLambda = MakeLinqLambda2(span, rangeVar, joinVar, resultProjection);

                        currentExpr = MakeChainedCall(span, currentExpr, "Join", new ExpressionNode[]
                        {
                            joinCollection, outerKeyLambda, innerKeyLambda, resultLambda
                        });
                        lastJoinVar = joinVar;
                        break;
                    }
                    case FromClauseSyntax additionalFrom:
                    {
                        // Additional from → SelectMany
                        var innerVar = additionalFrom.Identifier.Text;
                        var innerCollection = ConvertExpression(additionalFrom.Expression);
                        var lambda = MakeLinqLambda(span, rangeVar, innerCollection);
                        currentExpr = MakeChainedCall(span, currentExpr, "SelectMany", new ExpressionNode[] { lambda });
                        rangeVar = innerVar;
                        break;
                    }
                }
            }

            // Process the terminal select or group clause
            if (body.SelectOrGroup is SelectClauseSyntax selectClause)
            {
                var selector = ConvertLinqLambda(span, rangeVar, selectClause.Expression);
                var projection = selector.ExpressionBody!;

                if (lastJoinVar != null
                    && currentExpr is CallExpressionNode joinCall
                    && joinCall.Arguments.Count == 4)
                {
                    // Fold the select projection into the Join's result selector (4th arg),
                    // matching how C# compiles join...select into a single .Join() call.
                    var newResultLambda = MakeLinqLambda2(span, rangeVar, lastJoinVar, projection);
                    currentExpr = new CallExpressionNode(span, joinCall.Target, new ExpressionNode[]
                    {
                        joinCall.Arguments[0], joinCall.Arguments[1], joinCall.Arguments[2], newResultLambda
                    });
                }
                else if (body.Clauses.Count == 0
                    || selectClause.Expression is not IdentifierNameSyntax selected
                    || selected.Identifier.ValueText != rangeVar.TrimStart('@'))
                {
                    // A bare from/select must call Select even for an identity projection.
                    currentExpr = MakeChainedCall(span, currentExpr, "Select", new ExpressionNode[] { selector },
                        continuationReceiverType);
                }
            }
            else if (body.SelectOrGroup is GroupClauseSyntax groupClause)
            {
                var keySelector = ConvertLinqLambda(span, rangeVar, groupClause.ByExpression);
                if (groupClause.GroupExpression is IdentifierNameSyntax grouped
                    && grouped.Identifier.ValueText == rangeVar.TrimStart('@'))
                {
                    currentExpr = MakeChainedCall(span, currentExpr, "GroupBy", [keySelector]);
                }
                else
                {
                    var elementSelector = ConvertLinqLambda(span, rangeVar, groupClause.GroupExpression);
                    currentExpr = MakeChainedCall(span, currentExpr, "GroupBy", [keySelector, elementSelector]);
                }
            }

            // Handle continuation (into g ...)
            if (body.Continuation != null)
            {
                var resultType = (_semanticModel?.GetSymbolInfo(body.SelectOrGroup).Symbol as IMethodSymbol)?.ReturnType;
                continuationReceiverType = resultType != null && CanNameQueryParameterType(resultType)
                    ? TypeMapper.CSharpToCalor(resultType.ToDisplayString())
                    : null;
                rangeVar = body.Continuation.Identifier.Text;
                body = body.Continuation.Body;
            }
            else
            {
                body = null;
            }
        }

        return currentExpr;
    }

    private LambdaExpressionNode ConvertLinqLambda(TextSpan span, string parameter, ExpressionSyntax expression)
    {
        var savedPending = new List<StatementNode>(_pendingStatements);
        _pendingStatements.Clear();
        try
        {
            var parameterReferences = expression.DescendantNodesAndSelf()
                .OfType<IdentifierNameSyntax>()
                .Where(identifier => identifier.Identifier.ValueText == parameter.TrimStart('@'))
                .ToList();
            var parameterType = parameterReferences
                .Where(identifier => _semanticModel?.GetSymbolInfo(identifier).Symbol is IRangeVariableSymbol)
                .Select(identifier => _semanticModel!.GetTypeInfo(identifier).Type)
                .FirstOrDefault(type => type is not null && type.TypeKind != TypeKind.Error);
            if (parameterType != null && !CanNameQueryParameterType(parameterType))
                parameterType = null;
            var body = ConvertExpression(expression);
            if (_pendingStatements.Count > 0
                || !IsInlineNativeQuerySelector(expression)
                || parameterReferences.Count > 0 && parameterType == null)
            {
                // Query selectors are deferred, and IQueryable also requires an
                // expression lambda. Never hoist their work to query construction.
                // 0.30 has no inline raw C# expression; keep the containing member as C#.
                throw EscalateExpression(expression, "linq-query");
            }
            return MakeLinqLambda(span, parameter, body,
                parameterType == null ? null : TypeMapper.CSharpToCalor(parameterType.ToDisplayString()));
        }
        finally
        {
            _pendingStatements.Clear();
            _pendingStatements.AddRange(savedPending);
        }
    }

    private static bool IsInlineNativeQuerySelector(ExpressionSyntax expression) =>
        expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>().All(node => node switch
        {
            IdentifierNameSyntax or LiteralExpressionSyntax or BinaryExpressionSyntax
                or ParenthesizedExpressionSyntax => true,
            PrefixUnaryExpressionSyntax unary => unary.IsKind(SyntaxKind.UnaryMinusExpression)
                || unary.IsKind(SyntaxKind.UnaryPlusExpression)
                || unary.IsKind(SyntaxKind.LogicalNotExpression)
                || unary.IsKind(SyntaxKind.BitwiseNotExpression),
            InvocationExpressionSyntax { Expression: IdentifierNameSyntax } => node == expression,
            _ => false
        });

    private static bool CanNameQueryParameterType(ITypeSymbol type) => type switch
    {
        INamedTypeSymbol named => !named.IsAnonymousType && !named.IsTupleType
            && named.TypeArguments.All(CanNameQueryParameterType),
        IArrayTypeSymbol array => CanNameQueryParameterType(array.ElementType),
        _ => type.CanBeReferencedByName
    };

    /// <summary>
    /// Creates a single-parameter lambda expression node for LINQ operations.
    /// </summary>
    private LambdaExpressionNode MakeLinqLambda(TextSpan span, string paramName, ExpressionNode body, string? parameterType = null)
    {
        var id = _context.GenerateId("lam");
        var parameters = new List<LambdaParameterNode>
        {
            new LambdaParameterNode(span, paramName, parameterType)
        };
        return new LambdaExpressionNode(span, id, parameters, effects: null, isAsync: false,
            expressionBody: body, statementBody: null, attributes: new AttributeCollection());
    }

    /// <summary>
    /// Creates a two-parameter lambda expression node for LINQ join result selectors.
    /// </summary>
    private LambdaExpressionNode MakeLinqLambda2(TextSpan span, string param1, string param2, ExpressionNode body)
    {
        var id = _context.GenerateId("lam");
        var parameters = new List<LambdaParameterNode>
        {
            new LambdaParameterNode(span, param1, null),
            new LambdaParameterNode(span, param2, null)
        };
        return new LambdaExpressionNode(span, id, parameters, effects: null, isAsync: false,
            expressionBody: body, statementBody: null, attributes: new AttributeCollection());
    }

    /// <summary>
    /// Creates a chained method call node (e.g., collection.Where(...)).
    /// The receiver expression is emitted to Calor to form the target string.
    /// </summary>
    private CallExpressionNode MakeChainedCall(TextSpan span, ExpressionNode receiver, string methodName,
        IReadOnlyList<ExpressionNode> arguments, string? receiverType = null)
    {
        // Hoist complex receivers to temp bindings instead of embedding raw Calor
        // in the target string — section markers (§C, §NEW, etc.) break the parser
        // when they appear inside §C{...} target braces.
        if (receiver is ReferenceNode refNode)
        {
            return new CallExpressionNode(span, $"{refNode.Name}.{methodName}", arguments);
        }
        var tempName = _context.GenerateId("_chain", methodName);
        _pendingStatements.Add(new BindStatementNode(
            span, tempName, receiverType, false, receiver, new AttributeCollection()));
        return new CallExpressionNode(span, $"{tempName}.{methodName}", arguments);
    }

    private ListCreationNode ConvertListCreation(ObjectCreationExpressionSyntax objCreation, string elementType)
    {
        var id = _context.GenerateId("list");
        var elements = new List<ExpressionNode>();

        if (objCreation.Initializer != null)
        {
            _context.RecordFeatureUsage("list-initializer");
            foreach (var expr in objCreation.Initializer.Expressions)
            {
                elements.Add(ConvertExpression(expr));
            }
        }

        var listNode = new ListCreationNode(
            GetTextSpan(objCreation),
            id,
            id,
            elementType,
            elements,
            new AttributeCollection());
        _collectionCreationSyntax[listNode] = objCreation;
        return listNode;
    }

    private static bool IsDictionaryType(string typeName) =>
        typeName is "Dictionary" or "SortedDictionary" or "ConcurrentDictionary"
            or "FrozenDictionary" or "ImmutableDictionary" or "ImmutableSortedDictionary";

    private static bool ContainsPreservedDictionaryInitializer(ExpressionSyntax expression) =>
        expression.DescendantNodesAndSelf()
            .OfType<BaseObjectCreationExpressionSyntax>()
            .Any(creation => HasDictionaryInitializerOperations(creation.Initializer));

    private static string? TryMapPreservedDictionaryLocalType(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { Arity: 2 } dictionary
            || dictionary.DeclaringSyntaxReferences.Length != 0
            || (dictionary.OriginalDefinition.ContainingNamespace.ToDisplayString(),
                dictionary.OriginalDefinition.MetadataName) is not
                ("System.Collections.Generic", "Dictionary`2" or "SortedDictionary`2")
                and not ("System.Collections.Concurrent", "ConcurrentDictionary`2"))
        {
            return null;
        }

        var displayFormat = new SymbolDisplayFormat(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            miscellaneousOptions: SymbolDisplayFormat.MinimallyQualifiedFormat.MiscellaneousOptions);
        // Keep namespaces when only a using alias imports the dictionary or its arguments.
        // Permit the dictionary's own comma, not arbitrary unspellable nested type syntax.
        foreach (var argument in dictionary.TypeArguments)
        {
            var mappedArgument = TypeMapper.CSharpToCalor(
                argument.ToDisplayString(displayFormat));
            if (argument.TypeKind is TypeKind.Error or TypeKind.Dynamic
                || argument.IsAnonymousType || argument.IsTupleType
                || string.IsNullOrWhiteSpace(mappedArgument) || mappedArgument.Contains('?')
                || !IsSpellableInBindingHeader(mappedArgument))
            {
                return null;
            }
        }

        var mapped = TypeMapper.CSharpToCalor(
            type.ToDisplayString(displayFormat));
        return string.IsNullOrWhiteSpace(mapped) || mapped.Contains('?') ? null : mapped;
    }

    private static bool HasDictionaryInitializerOperations(InitializerExpressionSyntax? initializer) =>
        initializer?.Expressions.Any(expr =>
            expr is InitializerExpressionSyntax
            || expr is AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax }) == true;

    /// <summary>
    /// #1524: the type's members must be emitted in source order, because grouping fields before
    /// properties would change the order in which their initializers run. C# runs field and
    /// auto-property initializers in textual order, so a property initializer written before a
    /// field initializer (`P { get; } = new T { X = Next() }; int F = Next();`) would otherwise
    /// run after it.
    /// </summary>
    private static bool HasOrderSensitiveMemberInitializers(TypeDeclarationSyntax type)
    {
        if (HasDictionaryMemberInitializer(type))
            return true;
        static bool InitializedField(MemberDeclarationSyntax member) =>
            member is FieldDeclarationSyntax field && field.Declaration.Variables.Any(variable => variable.Initializer != null);
        static bool InitializedEvent(MemberDeclarationSyntax member) =>
            member is EventFieldDeclarationSyntax eventField
            && eventField.Declaration.Variables.Any(variable => variable.Initializer != null);
        // An initialized event is kept as member C# (ConvertEventFields), which the grouped layout
        // emits after every field and property: with any other initializer in the type, its
        // initializer would run out of order (verification pass: event then property).
        if (type.Members.Any(InitializedEvent)
            && type.Members.Any(member => InitializedField(member)
                || member is PropertyDeclarationSyntax { Initializer: not null }
                || InitializedEvent(member) && member != type.Members.First(InitializedEvent)))
            return true;
        var sawPropertyInitializer = false;
        foreach (var member in type.Members)
        {
            if (member is PropertyDeclarationSyntax { Initializer: not null })
                sawPropertyInitializer = true;
            else if (sawPropertyInitializer && InitializedField(member))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The grouped layout emits preserved members after the native ones. When a preserved
    /// member carries an initializer and the type has another initialized member, that would
    /// run the initializers out of declaration order, so the type keeps source order instead.
    /// </summary>
    private bool PreservesAnOrderedInitializer(TypeDeclarationSyntax type, IReadOnlyList<CSharpInteropBlockNode> interopBlocks)
    {
        static bool Initialized(MemberDeclarationSyntax member) => member switch
        {
            FieldDeclarationSyntax field => field.Declaration.Variables.Any(variable => variable.Initializer != null),
            EventFieldDeclarationSyntax eventField => eventField.Declaration.Variables.Any(variable => variable.Initializer != null),
            PropertyDeclarationSyntax { Initializer: not null } => true,
            _ => false
        };
        if (interopBlocks.Count == 0)
            return false;
        var initialized = type.Members.Where(Initialized).ToList();
        if (initialized.Count < 2)
            return false;
        var preservedStarts = interopBlocks.Select(block => block.Span.Start).ToHashSet();
        return initialized.Any(member => preservedStarts.Contains(GetTextSpan(member).Start));
    }

    private static bool HasDictionaryMemberInitializer(TypeDeclarationSyntax type) =>
        type.Members.SelectMany(member => member switch
        {
            FieldDeclarationSyntax field => field.Declaration.Variables
                .Select(variable => variable.Initializer),
            PropertyDeclarationSyntax property => [property.Initializer],
            _ => Enumerable.Empty<EqualsValueClauseSyntax?>()
        }).Where(initializer => initializer != null)
            .SelectMany(initializer => initializer!.DescendantNodes()
                .OfType<BaseObjectCreationExpressionSyntax>())
            .Any(creation => HasDictionaryInitializerOperations(creation.Initializer));

    private ExpressionNode PreserveDictionaryInitializer(BaseObjectCreationExpressionSyntax creation)
    {
        _context.RecordFeatureUsage("dictionary-initializer");
        throw EscalateExpression(creation, "dictionary-initializer", preserveMember: true);
    }

    /// <summary>
    /// #1524, #1541, #1595: the reason this creation's initializer has no faithful native form,
    /// or null when it converts natively. Native forms are:
    /// <list type="bullet">
    /// <item>an object initializer of plain <c>Name = value</c> assignments, emitted inline as
    /// <c>§NEW{T} Name = value §/NEW</c> (C# <c>new T(args) { Name = value }</c>), when the
    /// arguments and values are simple enough to stay in place;</item>
    /// <item>a <c>List&lt;T&gt;</c>/<c>HashSet&lt;T&gt;</c> collection initializer with no
    /// constructor arguments, as a <c>§LIST</c>/<c>§HSET</c> statement. Everywhere it cannot be a
    /// statement, <see cref="ConvertBlockLevelCollectionToNew"/> preserves it instead.</item>
    /// </list>
    /// Every other shape is preserved verbatim: a nested member initializer (<c>P = { … }</c>
    /// adds to or sets members of the existing <c>P</c>, it does not assign a new object), an
    /// indexer or <c>{ a, b }</c> element initializer, an Add-collection that is not List or
    /// HashSet, and any value whose conversion would be hoisted ahead of the creation.
    /// </summary>
    private string? InitializerPreservationReason(BaseObjectCreationExpressionSyntax creation)
    {
        var initializer = creation.Initializer;
        if (initializer == null || initializer.Expressions.Count == 0)
            return null;
        if (!IsInitializerSafePosition(creation))
            return "initializer-position";
        if (ReadsStructLocalMutatedByCall(creation))
            return "struct-local-mutation";
        // A cast to Nullable<T>, however spelled, loses its `?` in Calor (review r2, r3).
        if (_semanticModel != null && creation.SyntaxTree == _semanticModel.SyntaxTree
            && creation.DescendantNodes().OfType<CastExpressionSyntax>().Any(cast =>
                _semanticModel.GetTypeInfo(cast.Type).Type is
                {
                    OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
                }))
            return "nullable-cast";
        // A type or member name split across lines keeps its line break in Calor, which an inline
        // initializer or element line cannot hold (#1524 review).
        if (creation.DescendantNodes(node => node is not AnonymousFunctionExpressionSyntax)
                .Any(node => node is TypeSyntax or MemberAccessExpressionSyntax && node.ToString().Contains('\n')))
            return "multi-line-name";
        // Calls stay on their initializer line, so they run after the constructor and in source
        // order. If converting one hoists anything, WithoutHoistedInitializerValues preserves the
        // creation instead; if the emitter must move the creation, it moves it whole.
        // A nested creation whose own initializer converts natively is written inline too
        // (`§NEW{T} A = §NEW{U} B = 1 §/NEW §/NEW`, `§LIST{…} §NEW{U} B = 1 §/NEW §/LIST{…}`).
        bool Allowed(ExpressionSyntax value) =>
            IsInPlaceInitializerValue(value) || IsCallOnlyValue(value)
            || value is ObjectCreationExpressionSyntax { Initializer.Expressions.Count: > 0 } nested
                && (nested.Initializer.IsKind(SyntaxKind.ObjectInitializerExpression) || IsNativeCollectionCreation(nested))
                && InitializerPreservationReason(nested) == null;

        if (initializer.IsKind(SyntaxKind.ObjectInitializerExpression))
        {
            // A constructor argument with a marker is hoisted ahead of the enclosing statement.
            if (!AreMarkerFreeArguments(creation))
                return "object-initializer-arguments";
            foreach (var expression in initializer.Expressions)
            {
                if (expression is not AssignmentExpressionSyntax
                    {
                        RawKind: (int)SyntaxKind.SimpleAssignmentExpression,
                        Left: IdentifierNameSyntax,
                    } assignment)
                    return "object-initializer-member";
                if (assignment.Right is InitializerExpressionSyntax)
                    return "nested-member-initializer";
                if (!Allowed(assignment.Right))
                    return "object-initializer-value";
            }
            return null;
        }

        if (initializer.IsKind(SyntaxKind.CollectionInitializerExpression)
            && IsNativeCollectionCreation(creation)
            && initializer.Expressions.All(element => element is not InitializerExpressionSyntax
                && Allowed(element)
                // A block lambda is multi-line in Calor and cannot sit on an element line.
                && !element.DescendantNodesAndSelf().OfType<AnonymousFunctionExpressionSyntax>().Any()))
            return null;

        return "collection-initializer";
    }

    /// <summary>
    /// #1524/#1541 review r2: a natively converted creation must sit where nothing the converter
    /// hoists out of the enclosing expression can run ahead of a sibling: a local, field or
    /// property initializer, a <c>return</c>, an expression body, a lambda body, a plain
    /// <c>x = new …;</c> statement, a <c>foreach</c> source, or a value or element of another
    /// initializer (which that creation's own check covers). In an argument, a tuple, an anonymous
    /// object, an operator operand and the like, a hoisted §LIST/§NEW ran before the earlier
    /// siblings (`new { A = N, B = Take(new List&lt;int&gt; { Next() }) }`), so the creation stays C#.
    /// </summary>
    private bool IsInitializerSafePosition(ExpressionSyntax creation)
    {
        var (child, parent) = SkipParentheses(creation);
        return parent switch
        {
            InitializerExpressionSyntax => true,
            AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } nested => nested.Right == child,
            // An argument of a statement-level call: HoistComplexArguments binds it ahead of the
            // statement after the earlier arguments. The call has no receiver to evaluate first (a
            // method of this type, or a static method named through its type), and every argument
            // reaches its parameter without a user-defined conversion, which a temporary would
            // defer past the later arguments (review r3).
            ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation } list } argument =>
                argument.RefKindKeyword.IsKind(SyntaxKind.None) && argument.NameColon == null
                && (HasStableReceiver(invocation) && HasPlainArgumentConversions(list)
                    || CanHoistInertEventArguments(invocation))
                && IsStatementLevelExpression(invocation),
            ArgumentSyntax { Parent: ArgumentListSyntax { Parent: ObjectCreationExpressionSyntax { Initializer: null } outer } list } argument =>
                argument.RefKindKeyword.IsKind(SyntaxKind.None) && argument.NameColon == null
                && HasPlainArgumentConversions(list) && IsStatementLevelExpression(outer),
            _ => IsStatementLevelExpression(creation),
        };
    }

    /// <summary>
    /// The initializer reads a value-type local that a method call in the same statement can
    /// mutate through its receiver (`c.Change() + Read(new Notice { V = c })`): a hoisted
    /// creation would copy the local before the call ran.
    /// </summary>
    private bool ReadsStructLocalMutatedByCall(BaseObjectCreationExpressionSyntax creation)
    {
        if (_semanticModel == null || creation.SyntaxTree != _semanticModel.SyntaxTree
            || creation.Initializer == null
            || creation.FirstAncestorOrSelf<StatementSyntax>() is not { } statement)
            return false;
        var structLocals = creation.Initializer.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Select(name => _semanticModel.GetSymbolInfo(name).Symbol)
            .Where(symbol => symbol is ILocalSymbol { Type.IsValueType: true } or IParameterSymbol { Type.IsValueType: true })
            .ToList();
        if (structLocals.Count == 0)
            return false;
        return statement.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(invocation =>
            invocation.Expression is MemberAccessExpressionSyntax member
            && StripParentheses(member.Expression) is IdentifierNameSyntax receiver
            && structLocals.Contains(_semanticModel.GetSymbolInfo(receiver).Symbol, SymbolEqualityComparer.Default));
    }

    private static ExpressionSyntax StripParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;
        return expression;
    }

    private static (SyntaxNode Child, SyntaxNode? Parent) SkipParentheses(ExpressionSyntax expression)
    {
        SyntaxNode child = expression;
        var parent = expression.Parent;
        while (parent is ParenthesizedExpressionSyntax)
        {
            child = parent;
            parent = parent.Parent;
        }
        return (child, parent);
    }

    /// <summary>
    /// The expression is the whole value of its statement or member: a local, field or property
    /// initializer, a <c>return</c>, an expression body, a lambda expression body, a <c>foreach</c>
    /// source, a switch-expression arm, an expression statement, or the right side of a plain
    /// <c>x = …;</c> / <c>a[i] = …;</c> statement. Whatever the converter hoists out of it then runs
    /// just before it, after everything earlier.
    /// </summary>
    private bool IsConstant(ExpressionSyntax expression) =>
        _semanticModel != null && expression.SyntaxTree == _semanticModel.SyntaxTree
        && _semanticModel.GetConstantValue(expression).HasValue;

    /// <summary>A local or parameter that no lambda or local function in its member captures.</summary>
    private bool IsUncapturedLocal(ExpressionSyntax expression)
    {
        if (expression is not IdentifierNameSyntax || _semanticModel == null
            || expression.SyntaxTree != _semanticModel.SyntaxTree
            || _semanticModel.GetSymbolInfo(expression).Symbol is not { } symbol
            || symbol is not (ILocalSymbol or IParameterSymbol)
            // A by-reference parameter or ref local aliases storage other code can replace
            // (verification pass: `Set(ref Holder h) { h.Items = new List<int> { Change() }; }`).
            || symbol is IParameterSymbol { RefKind: not RefKind.None }
            || symbol is ILocalSymbol { IsRef: true })
            return false;
        var body = expression.Ancestors().FirstOrDefault(node =>
            node is BlockSyntax { Parent: BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax });
        if (body == null)
            return false;
        var flow = _semanticModel.AnalyzeDataFlow(body);
        return flow is { Succeeded: true } && !flow.Captured.Contains(symbol, SymbolEqualityComparer.Default);
    }

    private bool IsStatementLevelExpression(ExpressionSyntax expression)
    {
        var (child, parent) = SkipParentheses(expression);
        return parent switch
        {
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax or PropertyDeclarationSyntax } => true,
            ReturnStatementSyntax or ArrowExpressionClauseSyntax or ExpressionStatementSyntax => true,
            LambdaExpressionSyntax lambda => lambda.ExpressionBody == child,
            ForEachStatementSyntax forEach => forEach.Expression == child,
            // An arm's hoists stay in that arm's own branch (ConvertSwitchExpression).
            SwitchExpressionArmSyntax arm => arm.Expression == child,
            AssignmentExpressionSyntax
            {
                RawKind: (int)SyntaxKind.SimpleAssignmentExpression,
                Parent: ExpressionStatementSyntax,
            // Only a plain name: C# evaluates a receiver or an index before the right side, and
            // the hoisted creation would run first (review r3: `a[i] = new List<int> { Bump() }`).
            } assignment => assignment.Right == child && (assignment.Left is IdentifierNameSyntax
                || assignment.Left is MemberAccessExpressionSyntax
                {
                    RawKind: (int)SyntaxKind.SimpleMemberAccessExpression,
                } target && IsUncapturedLocal(target.Expression)
                // `a[0] = new …;` with a constant index into a local no lambda captures: nothing
                // the creation runs can change which element is stored to.
                || assignment.Left is ElementAccessExpressionSyntax element
                    && IsUncapturedLocal(element.Expression)
                    && element.ArgumentList.Arguments.All(index => index.RefKindKeyword.IsKind(SyntaxKind.None)
                        && IsConstant(index.Expression)
                        // ... and reaches the indexer without user code (verification pass:
                        // `implicit operator Key(int)` ran after the hoisted creation).
                        && !_semanticModel!.GetConversion(index.Expression).IsUserDefined)),
            _ => false,
        };
    }

    /// <summary>
    /// The call's receiver cannot be changed by code that runs before it: no receiver (a method of
    /// this type), a type or namespace name (a static call), or a local or parameter.
    /// </summary>
    private bool HasStableReceiver(InvocationExpressionSyntax invocation)
    {
        if (_semanticModel == null || invocation.SyntaxTree != _semanticModel.SyntaxTree)
            return false;
        // A delegate local or field would be read after the hoisted creation ran (review r3: a
        // captured local can be reassigned by an initializer value), so only methods qualify.
        if (invocation.Expression is IdentifierNameSyntax or GenericNameSyntax)
            return _semanticModel.GetSymbolInfo(invocation.Expression).Symbol is IMethodSymbol;
        return invocation.Expression is MemberAccessExpressionSyntax
            {
                RawKind: (int)SyntaxKind.SimpleMemberAccessExpression,
            } member
            && _semanticModel.GetSymbolInfo(invocation).Symbol is IMethodSymbol { IsStatic: true }
            && (member.Expression is PredefinedTypeSyntax
                || _semanticModel.GetSymbolInfo(member.Expression).Symbol is ITypeSymbol);
    }

    private bool CanHoistInertEventArguments(InvocationExpressionSyntax invocation)
    {
        if (_semanticModel == null || invocation.SyntaxTree != _semanticModel.SyntaxTree
            || invocation.Expression is not IdentifierNameSyntax
            || _semanticModel.GetSymbolInfo(invocation.Expression).Symbol is not IEventSymbol
            || _semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol { MethodKind: MethodKind.DelegateInvoke }
            || !IsStatementLevelExpression(invocation))
            return false;
        var arguments = invocation.ArgumentList.Arguments;
        return arguments.Any(argument => StripParentheses(argument.Expression) is BaseObjectCreationExpressionSyntax
        { Initializer.Expressions.Count: > 0 })
            && arguments.All(argument => argument.NameColon == null && argument.RefKindKeyword.IsKind(SyntaxKind.None)
                && IsInertInitializerValue(argument.Expression));
    }

    private bool IsInertInitializerValue(ExpressionSyntax expression, HashSet<INamedTypeSymbol>? constructing = null)
    {
        if (_semanticModel == null || expression.SyntaxTree != _semanticModel.SyntaxTree)
            return false;
        var conversion = _semanticModel.GetConversion(expression);
        // Check before constants: even `1` can invoke an implicit operator.
        if (!conversion.Exists || conversion.IsUserDefined
            || !(conversion.IsIdentity || conversion.IsReference || conversion.IsBoxing
                || conversion.IsNumeric || conversion.IsNullable || conversion.IsNullLiteral))
            return false;
        expression = StripParentheses(expression);
        if (expression is BaseObjectCreationExpressionSyntax creation)
            return IsInertCreation(creation, constructing);
        if (_semanticModel.GetConstantValue(expression).HasValue)
            return true;
        if (expression is ThisExpressionSyntax)
            return _semanticModel.GetTypeInfo(expression).Type is { IsReferenceType: true };
        return expression is IdentifierNameSyntax
            && _semanticModel.GetSymbolInfo(expression).Symbol is
                ILocalSymbol { RefKind: RefKind.None } or IParameterSymbol { RefKind: RefKind.None };
    }

    private bool IsInertCreation(BaseObjectCreationExpressionSyntax creation, HashSet<INamedTypeSymbol>? constructing)
    {
        if (_semanticModel == null || creation.SyntaxTree != _semanticModel.SyntaxTree
            || creation.ArgumentList is { Arguments.Count: > 0 }
            || _semanticModel.GetSymbolInfo(creation).Symbol is not IMethodSymbol
            { MethodKind: MethodKind.Constructor, Parameters.Length: 0, ContainingType.TypeKind: TypeKind.Class } constructor)
            return false;
        constructing ??= new(SymbolEqualityComparer.Default);
        if (!constructing.Add(constructor.ContainingType))
            return false;
        try
        {
            if (!IsInertConstruction(constructor.ContainingType, constructing))
                return false;
            return creation.Initializer == null
                || creation.Initializer.IsKind(SyntaxKind.ObjectInitializerExpression)
                    && creation.Initializer.Expressions.All(expression =>
                        expression is AssignmentExpressionSyntax
                        {
                            RawKind: (int)SyntaxKind.SimpleAssignmentExpression,
                            Left: IdentifierNameSyntax,
                        } assignment
                        && IsInertInitializerMember(_semanticModel.GetSymbolInfo(assignment.Left).Symbol)
                        && IsInertInitializerValue(assignment.Right, constructing));
        }
        finally
        {
            constructing.Remove(constructor.ContainingType);
        }
    }

    private static bool IsInertInitializerMember(ISymbol? member) => member switch
    {
        IFieldSymbol { IsStatic: false, IsConst: false, IsReadOnly: false } => true,
        IPropertySymbol
        {
            IsStatic: false, IsIndexer: false, IsVirtual: false, IsOverride: false,
            IsAbstract: false, SetMethod: not null, DeclaringSyntaxReferences.Length: 1
        } property => property.DeclaringSyntaxReferences[0].GetSyntax() is PropertyDeclarationSyntax
        {
            ExpressionBody: null, AccessorList: { } accessors
        } syntax
            && !syntax.Modifiers.Any(SyntaxKind.PartialKeyword)
            && accessors.Accessors.All(accessor => accessor.Body == null && accessor.ExpressionBody == null
                && accessor.SemicolonToken.IsKind(SyntaxKind.SemicolonToken)),
        _ => false,
    };

    private bool IsInertConstruction(INamedTypeSymbol type, HashSet<INamedTypeSymbol> constructing)
    {
        var coreAssembly = _semanticModel!.Compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
        var eventArgs = coreAssembly.GetTypeByMetadataName("System.EventArgs");
        for (INamedTypeSymbol? current = type; current != null; current = current.BaseType)
        {
            if (current.SpecialType == SpecialType.System_Object
                || SymbolEqualityComparer.Default.Equals(current, eventArgs))
                return true;
            if (current.IsRecord || current.IsGenericType || current.StaticConstructors.Length != 0
                || current.GetMembers().OfType<IMethodSymbol>().Any(method => method.MethodKind == MethodKind.Destructor)
                || current.DeclaringSyntaxReferences.Length == 0
                || current.InstanceConstructors.FirstOrDefault(ctor => ctor.Parameters.Length == 0) is not { } constructor)
                return false;
            foreach (var reference in current.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax() is not ClassDeclarationSyntax { ParameterList: null } declaration)
                    return false;
                foreach (var member in declaration.Members)
                {
                    var initializers = member switch
                    {
                        BaseFieldDeclarationSyntax field when !field.Modifiers.Any(SyntaxKind.StaticKeyword) =>
                            field.Declaration.Variables.Select(variable => variable.Initializer),
                        PropertyDeclarationSyntax property when !property.Modifiers.Any(SyntaxKind.StaticKeyword) =>
                            [property.Initializer],
                        _ => Enumerable.Empty<EqualsValueClauseSyntax?>(),
                    };
                    if (initializers.Any(initializer => initializer != null && !IsInertInitializerValue(initializer.Value, constructing)))
                        return false;
                }
            }
            if (!constructor.IsImplicitlyDeclared
                && (constructor.DeclaringSyntaxReferences.Length != 1
                    || constructor.DeclaringSyntaxReferences[0].GetSyntax() is not ConstructorDeclarationSyntax
                    {
                        Body.Statements.Count: 0, ExpressionBody: null
                    } syntax
                    || syntax.Initializer is { } initializer
                        && (!initializer.IsKind(SyntaxKind.BaseConstructorInitializer) || initializer.ArgumentList.Arguments.Count != 0)))
                return false;
        }
        return false;
    }

    /// <summary>Every argument converts to its parameter by identity, reference or boxing.</summary>
    private bool HasPlainArgumentConversions(ArgumentListSyntax list) =>
        _semanticModel != null && list.SyntaxTree == _semanticModel.SyntaxTree
        && list.Arguments.All(argument =>
        {
            // HoistComplexArguments leaves `this` in place, so a struct receiver would be copied
            // after the hoisted creation ran (verification pass: `Take(this, new X { V = Change() })`).
            if (StripParentheses(argument.Expression) is ThisExpressionSyntax)
                return false;
            var conversion = _semanticModel.GetConversion(argument.Expression);
            return conversion.Exists && !conversion.IsUserDefined
                && (conversion.IsIdentity || conversion.IsReference || conversion.IsBoxing);
        });

    /// <summary>
    /// #1541 review r2: a tuple, anonymous object or collection expression holding an object or
    /// collection initializer is kept as C# whole, so the initializer runs in its place among the
    /// other members (the creation itself is not in a safe position, see
    /// <see cref="IsInitializerSafePosition"/>; this keeps the siblings with it).
    /// </summary>
    private bool ContainsInitializerCreation(ExpressionSyntax expression) =>
        expression.DescendantNodes(node => node is not AnonymousFunctionExpressionSyntax)
            .OfType<BaseObjectCreationExpressionSyntax>()
            .Any(creation => creation.Initializer is { Expressions.Count: > 0 });

    private ExpressionNode PreserveInitializerContainer(ExpressionSyntax container, string reason)
    {
        _context.RecordFeatureUsage("initializer-interop");
        throw EscalateExpression(container, "initializer-interop", preserveMember: true);
    }

    /// <summary>
    /// <c>new List&lt;T&gt; { … }</c> or <c>new HashSet&lt;T&gt; { … }</c> of the BCL types, written
    /// with the unqualified generic name and no constructor arguments: the shapes §LIST/§HSET mean.
    /// </summary>
    private bool IsNativeCollectionCreation(BaseObjectCreationExpressionSyntax creation) =>
        creation is ObjectCreationExpressionSyntax
        {
            Type: GenericNameSyntax { Identifier.ValueText: "List" or "HashSet", TypeArgumentList.Arguments.Count: 1 },
            ArgumentList: null or { Arguments.Count: 0 },
            Initializer.RawKind: (int)SyntaxKind.CollectionInitializerExpression,
        }
        && (_semanticModel == null || creation.SyntaxTree != _semanticModel.SyntaxTree
            // An unresolved name (a snippet without its usings) is read as the BCL type, as before.
            || _semanticModel.GetTypeInfo(creation).Type is null or { TypeKind: TypeKind.Error }
            || _semanticModel.GetTypeInfo(creation).Type is INamedTypeSymbol
            {
                OriginalDefinition.MetadataName: "List`1" or "HashSet`1"
            } collectionType
            && collectionType.OriginalDefinition.ContainingNamespace.ToDisplayString() == "System.Collections.Generic");

    /// <summary>
    /// A method call whose receiver and arguments are marker-free (<see cref="IsMarkerFreeValue"/>)
    /// or are themselves such calls. Calor keeps nested calls on their initializer line, in order.
    /// A creation, array or lambda argument is not one: the emitter can hoist it ahead of the
    /// enclosing statement.
    /// </summary>
    private static bool IsCallOnlyValue(ExpressionSyntax expression) =>
        expression is InvocationExpressionSyntax invocation
        && (invocation.Expression is IdentifierNameSyntax { Identifier.ValueText: not "nameof" } or GenericNameSyntax
            || invocation.Expression is MemberAccessExpressionSyntax
            {
                RawKind: (int)SyntaxKind.SimpleMemberAccessExpression,
                Name: IdentifierNameSyntax or GenericNameSyntax,
            } member && (IsNameChain(member.Expression) || IsCallOnlyValue(member.Expression)))
        && invocation.ArgumentList.Arguments.All(argument =>
            argument.RefKindKeyword.IsKind(SyntaxKind.None) && argument.NameColon == null
            && (IsMarkerFreeValue(argument.Expression) || IsCallOnlyValue(argument.Expression)));

    /// <summary>
    /// An expression Calor writes without a section marker (§C, §NEW, §ARR, …): literals, names,
    /// simple member reads, and unary, binary and cast operators over those. The emitter never
    /// hoists such an expression, so it is safe as a constructor argument (which is hoisted when it
    /// carries a marker, ahead of the enclosing statement) and anywhere in an initializer.
    /// <c>default(T)</c> is excluded: it converts to an untyped <c>default</c> (#1524 review).
    /// </summary>
    private static bool IsMarkerFreeValue(ExpressionSyntax expression) => expression switch
    {
        // A literal whose text holds a section sign reads as a marker to the emitter (review r2).
        LiteralExpressionSyntax literal => !literal.Token.Text.Contains('§'),
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText != "nameof",
        ParenthesizedExpressionSyntax parenthesized => IsMarkerFreeValue(parenthesized.Expression),
        // `this` is written §THIS, and a member read on anything but a name chain is hoisted.
        MemberAccessExpressionSyntax member => IsNameChain(member),
        PrefixUnaryExpressionSyntax unary => unary.Kind() is SyntaxKind.UnaryMinusExpression
                or SyntaxKind.UnaryPlusExpression or SyntaxKind.LogicalNotExpression
                or SyntaxKind.BitwiseNotExpression
            && IsMarkerFreeValue(unary.Operand),
        BinaryExpressionSyntax binary => binary.Kind() is not (SyntaxKind.AsExpression or SyntaxKind.IsExpression)
            && IsMarkerFreeValue(binary.Left) && IsMarkerFreeValue(binary.Right),
        // A cast to a nullable value type loses its `?` in Calor (review r2): `(int?)n` became `(int)n`.
        CastExpressionSyntax cast => cast.Type is not NullableTypeSyntax && IsMarkerFreeValue(cast.Expression),
        _ => false,
    };

    /// <summary><c>a</c>, <c>a.b.c</c>, <c>int.MaxValue</c>: names Calor writes as they are.</summary>
    private static bool IsNameChain(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText != "nameof",
        PredefinedTypeSyntax => true,
        MemberAccessExpressionSyntax
        {
            RawKind: (int)SyntaxKind.SimpleMemberAccessExpression,
            Name: IdentifierNameSyntax,
        } member => IsNameChain(member.Expression),
        _ => false,
    };


    /// <summary>
    /// True for an initializer value or element that converts to an inline Calor expression the
    /// emitters keep in place: a marker-free value (<see cref="IsMarkerFreeValue"/>), <c>typeof</c>,
    /// a block-bodied lambda or an expression lambda whose body is marker-free or a call (its body
    /// runs when it is called; hoists from a block body stay inside it), and array or plain object
    /// creations whose sizes, elements and arguments are marker-free. Assignments, conditionals,
    /// switch expressions, await, queries and the like can be hoisted into a temporary ahead of the
    /// creation (changing evaluation order), or, at member level, out of the field initializer
    /// altogether, so they are not. Calls are handled by <see cref="IsCallOnlyValue"/>.
    /// </summary>
    private static bool IsInPlaceInitializerValue(ExpressionSyntax expression) => expression switch
    {
        _ when IsMarkerFreeValue(expression) => true,
        TypeOfExpressionSyntax => true,
        // `default(T)` anywhere in the body converts to an untyped `default` (review r2).
        AnonymousFunctionExpressionSyntax function when function.DescendantNodes().OfType<DefaultExpressionSyntax>().Any() => false,
        AnonymousMethodExpressionSyntax => true,
        LambdaExpressionSyntax { ExpressionBody: null } => true,
        LambdaExpressionSyntax { ExpressionBody: { } body } => IsMarkerFreeValue(body) || IsCallOnlyValue(body)
            || StripParentheses(body) is BaseObjectCreationExpressionSyntax,
        // `new T[n]` / `new T[] { a, b }`: §ARR stays inline when its sizes and elements do.
        ArrayCreationExpressionSyntax array =>
            array.Type.RankSpecifiers.SelectMany(rank => rank.Sizes)
                .All(size => size is OmittedArraySizeExpressionSyntax || IsMarkerFreeValue(size))
            && (array.Initializer?.Expressions.All(IsMarkerFreeValue) ?? true),
        // `new T()` / `new T(1, x)`: §NEW stays inline when its arguments carry no marker.
        ObjectCreationExpressionSyntax { Initializer: null } creation => AreMarkerFreeArguments(creation),
        _ => false,
    };

    private static bool AreMarkerFreeArguments(BaseObjectCreationExpressionSyntax creation) =>
        creation.ArgumentList?.Arguments.All(argument => argument.RefKindKeyword.IsKind(SyntaxKind.None)
            && argument.NameColon == null && IsMarkerFreeValue(argument.Expression)) ?? true;

    /// <summary>
    /// Keeps the complete containing boundary when an initializer has no native form.
    /// </summary>
    private ExpressionNode PreserveInitializer(BaseObjectCreationExpressionSyntax creation, string reason)
    {
        _context.RecordFeatureUsage("initializer-interop");
        throw EscalateExpression(creation, "initializer-interop", preserveMember: true);
    }

    private DictionaryCreationNode ConvertDictionaryCreation(ObjectCreationExpressionSyntax objCreation, string keyType, string valueType)
    {
        var id = _context.GenerateId("dict");
        var entries = new List<KeyValuePairNode>();

        if (objCreation.Initializer != null)
        {
            _context.RecordFeatureUsage("dictionary-initializer");
            foreach (var expr in objCreation.Initializer.Expressions)
            {
                if (expr is InitializerExpressionSyntax kvInit &&
                    kvInit.Expressions.Count == 2)
                {
                    // { key, value } syntax
                    var key = ConvertExpression(kvInit.Expressions[0]);
                    var value = ConvertExpression(kvInit.Expressions[1]);
                    // Convert block-level collections to inline for dict values
                    if (IsBlockLevelCollection(value))
                        value = ConvertBlockLevelCollectionToNew(value, ExtractTypeHint(kvInit.Expressions[1]));
                    entries.Add(new KeyValuePairNode(GetTextSpan(expr), key, value));
                }
            }
        }

        var dictionaryNode = new DictionaryCreationNode(
            GetTextSpan(objCreation),
            id,
            id,
            keyType,
            valueType,
            entries,
            new AttributeCollection());
        _collectionCreationSyntax[dictionaryNode] = objCreation;
        return dictionaryNode;
    }

    private SetCreationNode ConvertHashSetCreation(ObjectCreationExpressionSyntax objCreation, string elementType)
    {
        var id = _context.GenerateId("set");
        var elements = new List<ExpressionNode>();

        if (objCreation.Initializer != null)
        {
            _context.RecordFeatureUsage("hashset-initializer");
            foreach (var expr in objCreation.Initializer.Expressions)
            {
                elements.Add(ConvertExpression(expr));
            }
        }

        var setNode = new SetCreationNode(
            GetTextSpan(objCreation),
            id,
            id,
            elementType,
            elements,
            new AttributeCollection());
        _collectionCreationSyntax[setNode] = objCreation;
        return setNode;
    }

    private ExpressionNode ConvertConditionalExpression(ConditionalExpressionSyntax conditional)
    {
        var span = GetTextSpan(conditional);

        if (conditional.WhenFalse is ThrowExpressionSyntax ||
            conditional.WhenTrue is ThrowExpressionSyntax)
        {
            _context.RecordFeatureUsage("ternary-throw");
            _context.IncrementConverted();
            return new ConditionalExpressionNode(span,
                ConvertExpression(conditional.Condition),
                ConvertExpression(conditional.WhenTrue),
                ConvertExpression(conditional.WhenFalse));
        }

        // 0.30: nested ternaries stay one native `?:` expression at any depth. The legacy
        // if/else decomposition bound an untyped result temp (not native) and moved the
        // branches' evaluation ahead of the rest of the enclosing expression.
        // Standard ternary: cond ? then : else
        var cond = ConvertExpression(conditional.Condition);
        var whenTrue = ConvertExpression(conditional.WhenTrue);
        var whenFalse = ConvertExpression(conditional.WhenFalse);

        // Hoist §NEW with initializers from ternary branches — multi-line §NEW
        // breaks parsing when embedded inside an inline §IF expression
        whenTrue = HoistIfComplex(whenTrue, span);
        whenFalse = HoistIfComplex(whenFalse, span);

        return new ConditionalExpressionNode(span, cond, whenTrue, whenFalse);
    }


    private ExpressionNode ConvertCastExpression(CastExpressionSyntax cast)
    {
        _context.RecordFeatureUsage("cast");
        var targetType = cast.Type.ToString();
        var innerExpr = ConvertExpression(cast.Expression);
        // Convert block-level collections to inline for cast operands
        if (IsBlockLevelCollection(innerExpr))
            innerExpr = ConvertBlockLevelCollectionToNew(innerExpr, ExtractTypeHint(cast.Expression));
        var span = GetTextSpan(cast);

        // Convert char casts to native char operations
        // Use heuristics to avoid incorrect conversions:
        // - (int)c where c is a single character variable → char-code
        // - (char)n where n is a numeric variable/literal → char-from-code
        var sourceExprStr = cast.Expression.ToString();

        if (targetType == "int" || targetType == "Int32")
        {
            // Only convert to char-code if the source looks like a char:
            // - Single character variable names (c, ch, character, etc.)
            // - Char literals ('a')
            // - String indexer (s[0])
            // - Explicitly typed char expressions
            if (LooksLikeCharExpression(cast.Expression, sourceExprStr))
            {
                _context.RecordFeatureUsage("native-char-op");
                return new CharOperationNode(span, CharOp.CharCode, new[] { innerExpr });
            }
        }
        else if (targetType == "char" || targetType == "Char")
        {
            // Only convert to char-from-code if the source looks like an int:
            // - Numeric literals (65)
            // - Variables with numeric-sounding names (n, num, code, charCode, etc.)
            // - Arithmetic expressions
            if (LooksLikeIntExpression(cast.Expression, sourceExprStr))
            {
                _context.RecordFeatureUsage("native-char-op");
                return new CharOperationNode(span, CharOp.CharFromCode, new[] { innerExpr });
            }
        }

        // Fall back to type cast operation for ambiguous cases
        var calorType = TypeMapper.CSharpToCalor(StripArrayReferenceNullableAnnotations(cast.Type));
        return new TypeOperationNode(span, TypeOp.Cast, innerExpr, calorType);
    }

    private string StripArrayReferenceNullableAnnotations(TypeSyntax type)
    {
        if (type is NullableTypeSyntax nullable
            && _semanticModel?.GetTypeInfo(nullable).Type?.IsReferenceType == true)
            return StripArrayReferenceNullableAnnotations(nullable.ElementType);

        if (type is ArrayTypeSyntax array)
        {
            var element = StripArrayReferenceNullableAnnotations(array.ElementType);
            return element + string.Concat(array.RankSpecifiers.Select(rank => rank.ToString()));
        }

        return type.ToString();
    }

    private static bool LooksLikeCharExpression(ExpressionSyntax expr, string exprStr)
    {
        // Char literals
        if (expr is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.CharacterLiteralExpression))
            return true;

        // String indexer: s[0], str[i], etc.
        if (expr is ElementAccessExpressionSyntax)
            return true;

        // Common char variable names
        var lowerExpr = exprStr.ToLowerInvariant();
        if (lowerExpr is "c" or "ch" or "char" or "character" or "letter" or "digit")
            return true;

        // Variables starting with 'c' followed by uppercase (cChar, cValue, etc.)
        if (exprStr.Length >= 2 && exprStr[0] == 'c' && char.IsUpper(exprStr[1]))
            return true;

        return false;
    }

    private static bool LooksLikeIntExpression(ExpressionSyntax expr, string exprStr)
    {
        // Numeric literals
        if (expr is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.NumericLiteralExpression))
            return true;

        // Arithmetic expressions
        if (expr is BinaryExpressionSyntax)
            return true;

        // Common int variable names
        var lowerExpr = exprStr.ToLowerInvariant();
        if (lowerExpr is "n" or "i" or "num" or "code" or "charcode" or "ascii" or "value" or "index")
            return true;

        return false;
    }

    private static bool HasStatementTemporaryContext(ExpressionSyntax expression)
    {
        // Field/property defaults and constructor arguments cannot drain statement temporaries.
        foreach (var ancestor in expression.Ancestors())
        {
            if (ancestor is VariableDeclarationSyntax { Variables.Count: > 1 })
                return false;
            if (ancestor is StatementSyntax or AnonymousFunctionExpressionSyntax)
                return true;
            if (ancestor is ArrowExpressionClauseSyntax arrow)
                return arrow.Parent is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax;
            if (ancestor is MemberDeclarationSyntax or ConstructorInitializerSyntax)
                return false;
        }
        return false;
    }

    private ExpressionNode ConvertEagerArrayUpdate(ExpressionSyntax expression)
    {
        if (_semanticModel == null || expression.SyntaxTree != _semanticModel.SyntaxTree)
            throw EscalateExpression(expression, "compound-assignment-order");
        var savedOperands = _evaluatedOperands;
        _evaluatedOperands = savedOperands == null ? [] : new(savedOperands);
        try
        {
            var displayFormat = SymbolDisplayFormat.FullyQualifiedFormat
                .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted)
                .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
            ExpressionNode Capture(ExpressionSyntax operand) => CaptureEvaluatedOperand(operand);

            var span = GetTextSpan(expression);
            if (expression is ElementAccessExpressionSyntax access)
            {
                if (_semanticModel.GetOperation(access) is not
                    Microsoft.CodeAnalysis.Operations.IArrayElementReferenceOperation)
                    throw EscalateExpression(expression, "compound-assignment-order");
                if (access.ArgumentList.Arguments.Count > 1)
                    _context.RecordFeatureUsage("multidim-array");
                var receiver = Capture(access.Expression);
                var indices = access.ArgumentList.Arguments.Select(argument => Capture(argument.Expression)).ToList();
                return indices.Count == 1
                    ? new ArrayAccessNode(span, receiver, indices[0])
                    : new MultiDimArrayAccessNode(span, receiver, indices);
            }

            var typeInfo = _semanticModel.GetTypeInfo(expression);
            if ((typeInfo.Type ?? typeInfo.ConvertedType) is not IArrayTypeSymbol arrayType)
                throw EscalateExpression(expression, "compound-assignment-order");
            if (expression is InitializerExpressionSyntax)
                _context.RecordFeatureUsage("array-initializer");
            if (arrayType.Rank > 1)
                _context.RecordFeatureUsage("multidim-array");
            var initializer = expression switch
            {
                ArrayCreationExpressionSyntax creation => creation.Initializer,
                ImplicitArrayCreationExpressionSyntax creation => creation.Initializer,
                InitializerExpressionSyntax initialization => initialization,
                _ => null
            };
            var dimensions = expression is ArrayCreationExpressionSyntax explicitCreation
                ? explicitCreation.Type.RankSpecifiers[0].Sizes
                    .Where(size => size is not OmittedArraySizeExpressionSyntax).Select(Capture).ToList()
                : [];
            var elementType = TypeMapper.CSharpToCalor(arrayType.ElementType.ToDisplayString(displayFormat));
            var id = _context.GenerateId("arr");
            ExpressionNode Allocate(IReadOnlyList<ExpressionNode> sizes) => arrayType.Rank == 1
                ? new ArrayCreationNode(span, id, id, elementType, sizes[0], [], new AttributeCollection())
                : new MultiDimArrayCreationNode(span, id, id, elementType, arrayType.Rank,
                    sizes, []);

            if (initializer == null)
                return Allocate(dimensions);

            if (dimensions.Count == 0)
            {
                var level = initializer;
                for (var dimension = 0; dimension < arrayType.Rank; dimension++)
                {
                    dimensions.Add(new IntLiteralNode(span, level.Expressions.Count));
                    if (dimension + 1 < arrayType.Rank)
                        level = level.Expressions.FirstOrDefault() as InitializerExpressionSyntax
                            ?? throw EscalateExpression(expression, "compound-assignment-order");
                }
            }

            // C# allocates before any initializer expression or element conversion runs.
            var arrayName = _context.GenerateId("_initializedArray");
            _pendingStatements.Add(new BindStatementNode(span, arrayName, null, false,
                Allocate(dimensions), new AttributeCollection()));
            var array = new ReferenceNode(span, arrayName, isVerbatim: true);
            void Fill(InitializerExpressionSyntax level, List<ExpressionNode> indices)
            {
                for (var index = 0; index < level.Expressions.Count; index++)
                {
                    var element = level.Expressions[index];
                    List<ExpressionNode> position = [.. indices, new IntLiteralNode(span, index)];
                    if (position.Count < arrayType.Rank)
                    {
                        if (element is not InitializerExpressionSyntax nested)
                            throw EscalateExpression(element, "compound-assignment-order");
                        Fill(nested, position);
                        continue;
                    }
                    var value = ConvertExpression(element);
                    ExpressionNode target = position.Count == 1
                        ? new ArrayAccessNode(span, array, position[0])
                        : new MultiDimArrayAccessNode(span, array, position);
                    _pendingStatements.Add(new AssignmentStatementNode(GetTextSpan(element), target, value));
                    // The store also forces the element's implicit conversion before the next update.
                    _evaluatedOperands.Add(element);
                }
            }
            Fill(initializer, []);
            return array;
        }
        finally
        {
            _evaluatedOperands = savedOperands;
        }
    }

    private ExpressionNode ConvertArrayCreation(ArrayCreationExpressionSyntax arrayCreation)
    {
        // Detect multidimensional arrays (int[,], int[,,])
        if (arrayCreation.Type.RankSpecifiers.Count > 0)
        {
            var rankSpec = arrayCreation.Type.RankSpecifiers[0];
            if (rankSpec.Rank > 1)
            {
                return ConvertMultiDimArrayCreation(arrayCreation, rankSpec.Rank);
            }
        }

        // #1132 (F5-ARRAY-05): `new int[][] { … }` creates an array of int[]. Roslyn's
        // ElementType is the innermost `int`; the remaining rank specifiers belong to
        // the element type (it was emitted as an int array, CS0029 per element).
        var elementType = TypeMapper.CSharpToCalor(arrayCreation.Type.ElementType.ToString()
            + string.Concat(arrayCreation.Type.RankSpecifiers.Skip(1).Select(rank => rank.ToString())));
        var id = _context.GenerateId("arr", elementType);
        var name = id;

        ExpressionNode? size = null;
        var initializer = new List<ExpressionNode>();

        if (arrayCreation.Type.RankSpecifiers.Count > 0)
        {
            var rank = arrayCreation.Type.RankSpecifiers[0];
            if (rank.Sizes.Count > 0 && rank.Sizes[0] is ExpressionSyntax sizeExpr
                && sizeExpr is not OmittedArraySizeExpressionSyntax)
            {
                size = ConvertInPlace(sizeExpr, always: true);
            }
        }

        if (arrayCreation.Initializer != null)
        {
            initializer = arrayCreation.Initializer.Expressions
                .Select(ConvertArrayElement)
                .ToList();
        }

        // #1132: `new T[0]` and `new T[] {}` are fresh arrays (`new int[0] == new int[0]`
        // is false), so they stay sized creations rather than the shared Array.Empty<T>().
        if (size == null && initializer.Count == 0)
            size = new IntLiteralNode(GetTextSpan(arrayCreation), 0);

        return new ArrayCreationNode(GetTextSpan(arrayCreation), id, name, elementType, size, initializer, new AttributeCollection());
    }

    private ExpressionNode ConvertImplicitArrayCreation(ImplicitArrayCreationExpressionSyntax implicitArray)
    {
        // #1132: `new[,] { … }` is rectangular; convert it with its created type, or
        // preserve it when that type is unknown.
        if (implicitArray.Commas.Count > 0)
        {
            if (_semanticModel != null && implicitArray.SyntaxTree == _semanticModel.SyntaxTree
                && _semanticModel.GetTypeInfo(implicitArray).Type is IArrayTypeSymbol { ElementType.TypeKind: not TypeKind.Error } created
                && SyntaxFactory.ParseTypeName(created.ToDisplayString()) is ArrayTypeSyntax createdType)
                return ConvertMultiDimArray(createdType, implicitArray.Initializer, GetTextSpan(implicitArray), created.Rank);
            throw EscalateExpression(implicitArray, "multidim-array");
        }

        var id = _context.GenerateId("arr");
        var initializer = implicitArray.Initializer.Expressions
            .Select(ConvertArrayElement)
            .ToList();

        // Try declared type first, fall back to inferring from first element
        // #1132: Roslyn's best common type first; guessing from the first element made
        // `new[] { S(1), S(2) }` an object[].
        // The created type, not the receiving one: `object[] a = new[] { "a" }` is a string[].
        var elementType = (_semanticModel != null && implicitArray.SyntaxTree == _semanticModel.SyntaxTree
                && _semanticModel.GetTypeInfo(implicitArray).Type is IArrayTypeSymbol { ElementType.TypeKind: not TypeKind.Error } inferred
                    // Nullability stays with the binder's per-element view.
                    ? TypeMapper.CSharpToCalor(inferred.ElementType
                        .WithNullableAnnotation(Microsoft.CodeAnalysis.NullableAnnotation.None).ToDisplayString())
                    : null)
            ?? TryGetDeclaredArrayElementType(implicitArray)
            ?? InferElementType(initializer);

        return new ArrayCreationNode(GetTextSpan(implicitArray), id, id, elementType, null, initializer, new AttributeCollection());
    }

    private ExpressionNode ConvertInitializerExpression(InitializerExpressionSyntax initExpr)
    {
        switch (initExpr.Kind())
        {
            case SyntaxKind.ArrayInitializerExpression:
            {
                _context.RecordFeatureUsage("array-initializer");
                // #1132: `T[,] g = { { … } };` - a bare initializer of a declared
                // multi-dimensional array is the same rectangular creation.
                var declared = initExpr.Parent is EqualsValueClauseSyntax clause
                    ? clause.Parent switch
                    {
                        VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.Type,
                        PropertyDeclarationSyntax property => property.Type,
                        _ => null
                    } as ArrayTypeSyntax
                    : null;
                if (declared != null && declared.RankSpecifiers[0].Rank > 1)
                {
                    return ConvertMultiDimArray(declared, initExpr, GetTextSpan(initExpr), declared.RankSpecifiers[0].Rank);
                }
                var id = _context.GenerateId("arr");
                var initializer = initExpr.Expressions
                    .Select(ConvertArrayElement)
                    .ToList();
                var elementType = TryGetDeclaredArrayElementType(initExpr) ?? InferElementType(initializer);
                return new ArrayCreationNode(GetTextSpan(initExpr), id, id, elementType,
                    initializer.Count == 0 ? new IntLiteralNode(GetTextSpan(initExpr), 0) : null,
                    initializer, new AttributeCollection());
            }

            case SyntaxKind.CollectionInitializerExpression:
            {
                // { item1, item2, ... } — convert to list creation
                _context.RecordFeatureUsage("list-initializer");
                var id = _context.GenerateId("list");
                var items = initExpr.Expressions
                    .Select(ConvertExpression)
                    .ToList();
                var elementType = InferElementType(items);
                var listNode = new ListCreationNode(GetTextSpan(initExpr), id, id, elementType, items, new AttributeCollection());
                _collectionCreationSyntax[listNode] = initExpr;
                return listNode;
            }

            case SyntaxKind.ObjectInitializerExpression:
            {
                // { Name = value, ... } — convert to list of assignment expressions
                // Since this is a standalone initializer (not part of new()), emit as array of assignments
                _context.RecordFeatureUsage("object-initializer");
                var items = initExpr.Expressions
                    .Select(ConvertExpression)
                    .ToList();
                if (items.Count == 0)
                    return DefaultValue(initExpr, GetTextSpan(initExpr));
                // Wrap in an array node as a collection of property assignments
                var id = _context.GenerateId("init");
                return new ArrayCreationNode(GetTextSpan(initExpr), id, id, "object", null, items, new AttributeCollection());
            }

            case SyntaxKind.ComplexElementInitializerExpression:
            {
                // { key, value } or { single } — convert elements to array
                var items = initExpr.Expressions
                    .Select(ConvertExpression)
                    .ToList();
                if (items.Count == 1)
                    return items[0];
                var id = _context.GenerateId("arr");
                var elementType = InferElementType(items);
                return new ArrayCreationNode(GetTextSpan(initExpr), id, id, elementType, null, items, new AttributeCollection());
            }

            default:
                return CreateFallbackExpression(initExpr, "unsupported-initializer");
        }
    }

    /// <summary>
    /// Tries to infer the type of a lambda parameter using the semantic model.
    /// Returns null if the semantic model is unavailable or the type cannot be resolved.
    /// </summary>
    private string? TryInferLambdaParameterType(ParameterSyntax parameter)
    {
        if (_semanticModel == null) return null;

        try
        {
            var symbol = _semanticModel.GetDeclaredSymbol(parameter);
            if (symbol is IParameterSymbol paramSymbol && paramSymbol.Type != null
                && paramSymbol.Type.SpecialType != SpecialType.System_Object
                // #1097: a parameter whose type inference FAILED gets a nameless
                // error type that displays as "?" — or as "IGrouping<?, T>" / "?[]"
                // when nested — which is not a Calor type. "Could not infer" is the
                // honest answer; the emitter then writes its usual placeholder
                // instead of a spelling the binder cannot canonicalize. An error type
                // that carries a NAME (an explicitly typed parameter whose type lives
                // in another file of the single-file conversion compilation) keeps
                // that name: it is a real spelling, and dropping it would change what
                // the binder is told for no reason.
                && !ContainsUnnamedErrorType(paramSymbol.Type))
            {
                var mapped = TypeMapper.CSharpToCalor(paramSymbol.Type.ToDisplayString());
                return IsCanonicalizableCalorType(mapped) ? mapped : null;
            }
        }
        catch
        {
            // Semantic model queries can fail if compilation has errors; fall through gracefully
        }

        return null;
    }

    /// <summary>
    /// True when <paramref name="type"/> is, or structurally contains, a Roslyn
    /// error type with no name — the "?" of a failed inference — as opposed to an
    /// unresolved but explicitly written type name.
    /// </summary>
    private static bool ContainsUnnamedErrorType(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Error && string.IsNullOrEmpty(type.Name))
            return true;
        return type switch
        {
            IArrayTypeSymbol array => ContainsUnnamedErrorType(array.ElementType),
            IPointerTypeSymbol pointer => ContainsUnnamedErrorType(pointer.PointedAtType),
            INamedTypeSymbol named => named.TypeArguments.Any(ContainsUnnamedErrorType)
                || (named.ContainingType != null && ContainsUnnamedErrorType(named.ContainingType)),
            _ => false,
        };
    }

    /// <summary>
    /// #1097 second source: when the semantic model cannot type a lambda
    /// parameter (the delegate type itself is unresolved — e.g. <c>Func&lt;int,int&gt;</c>
    /// without <c>using System;</c>), the delegate's written type arguments still
    /// say what the parameter is. Reads the enclosing declaration's type syntax
    /// (no semantic model needed), then the converted type, for the
    /// <c>Func</c> / <c>Action</c> / <c>Predicate</c> families whose arity matches.
    /// </summary>
    private string? TryInferLambdaParameterTypeFromDelegate(LambdaExpressionSyntax lambda, int index, int parameterCount)
    {
        // Review m3: the whole body sits inside the try. This method exists so an
        // un-canonicalizable spelling never reaches the binder; letting an
        // exception escape from the syntax branch would defeat that.
        try
        {
            if (lambda.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }
                && declaration.Type is GenericNameSyntax generic
                && TryDelegateArity(generic.Identifier.Text, parameterCount, out var expectedArity)
                && generic.TypeArgumentList.Arguments.Count == expectedArity)
            {
                var written = TypeMapper.CSharpToCalor(generic.TypeArgumentList.Arguments[index].ToString());
                if (IsCanonicalizableCalorType(written))
                    return written;
            }

            if (_semanticModel == null) return null;
            var typeInfo = _semanticModel.GetTypeInfo(lambda);
            if ((typeInfo.ConvertedType ?? typeInfo.Type) is INamedTypeSymbol named
                && TryDelegateArity(named.Name, parameterCount, out var arity)
                && named.TypeArguments.Length == arity
                && IsSystemDelegateNamespace(named.ContainingNamespace)
                && !ContainsUnnamedErrorType(named.TypeArguments[index]))
            {
                var mapped = TypeMapper.CSharpToCalor(named.TypeArguments[index].ToDisplayString());
                if (IsCanonicalizableCalorType(mapped))
                    return mapped;
            }
        }
        catch
        {
            // Best-effort, like TryInferLambdaParameterType.
        }
        return null;
    }

    /// <summary>
    /// Review m4: <c>Func</c> / <c>Action</c> / <c>Predicate</c> are matched by name.
    /// For a RESOLVED type the caller also checks that it lives in <c>System</c>
    /// (<see cref="IsSystemDelegateNamespace"/>). The syntax branch cannot: the
    /// name is unresolved there, which is precisely why that branch exists. A
    /// user-defined <c>Func&lt;T,R&gt;</c> whose type arguments are in the same
    /// order would be read the same way - the same assumption the C# reader makes,
    /// and it only ever supplies a type the parameter had no other spelling for.
    /// </summary>
    private static bool TryDelegateArity(string delegateName, int parameterCount, out int typeArgumentCount)
    {
        switch (delegateName)
        {
            case "Func":
                typeArgumentCount = parameterCount + 1;
                return true;
            case "Action":
                typeArgumentCount = parameterCount;
                return parameterCount > 0;
            case "Predicate":
                typeArgumentCount = 1;
                return parameterCount == 1;
            default:
                typeArgumentCount = 0;
                return false;
        }
    }

    /// <summary>Review m4: the resolved delegate must be one of System's.</summary>
    private static bool IsSystemDelegateNamespace(INamespaceSymbol? ns)
        => ns != null && ns.Name == "System" && (ns.ContainingNamespace?.IsGlobalNamespace ?? false);

    /// <summary>
    /// #1097 belt-and-braces: the inferred spelling must survive the binder's
    /// <see cref="Binding.TypeIdentity.Canonicalize"/> — a spelling it rejects would
    /// surface later as an AnalysisICE (Calor0932) that abandons the enclosing member.
    /// </summary>
    private static bool IsCanonicalizableCalorType(string? mapped)
    {
        if (string.IsNullOrWhiteSpace(mapped))
            return false;
        try
        {
            Binding.TypeIdentity.Canonicalize(mapped);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string? TryGetDeclaredArrayElementType(SyntaxNode node)
    {
        // Walk up: InitializerExpression -> EqualsValueClause -> VariableDeclarator -> VariableDeclaration
        if (node.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } })
        {
            // #1132: the leftmost rank specifier is the declared array's own; the rest
            // belong to its element (`int[][,]` holds int[,]).
            if (declaration.Type is ArrayTypeSyntax arrayType)
                return TypeMapper.CSharpToCalor(arrayType.ElementType.ToString()
                    + string.Concat(arrayType.RankSpecifiers.Skip(1).Select(rank => rank.ToString())));
            var typeStr = declaration.Type.ToString();
            // Handle single-dimensional arrays: "double[]"
            if (typeStr.EndsWith("[]"))
            {
                var csharpElement = typeStr[..^2];
                return TypeMapper.CSharpToCalor(csharpElement);
            }
            // Handle multi-dimensional arrays: "int[,]", "int[,,]", etc.
            var bracketStart = typeStr.IndexOf('[');
            if (bracketStart > 0 && typeStr.EndsWith("]"))
            {
                var csharpElement = typeStr[..bracketStart];
                return TypeMapper.CSharpToCalor(csharpElement);
            }
        }
        return null;
    }


    private static string InferElementType(List<ExpressionNode> elements)
    {
        if (elements.Count == 0) return "object";
        return elements[0] switch
        {
            IntLiteralNode => "i32",
            FloatLiteralNode => "f64",
            DecimalLiteralNode => "decimal",
            StringLiteralNode => "str",
            BoolLiteralNode => "bool",
            _ => "object"
        };
    }

    /// <summary>
    /// #1132: converts an array element, size or multi-dimensional index (always), or an index containing an assignment,
    /// as a conditional operand: a statement it would need ahead of it (an assignment,
    /// <c>x++</c>, a decomposed chain) is captured in place or preserved as C#, so the
    /// expression is not run early, out of order with its siblings, or twice (an
    /// assignment expression is otherwise queued AND its right side kept as the value).
    /// </summary>
    private ExpressionNode ConvertInPlace(ExpressionSyntax expression, bool always = false)
    {
        // A lambda element evaluates nothing when the array is built; its body keeps
        // its own statement context.
        if (expression is AnonymousFunctionExpressionSyntax
            || !always && !expression.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any())
            return ConvertExpression(expression);
        _conditionalRegionDepth++;
        try
        {
            return ConvertExpression(expression);
        }
        finally
        {
            _conditionalRegionDepth--;
        }
    }

    /// <summary>
    /// Converts an array element in place. An element that needs statements or a
    /// multiline body cannot stay inside an inline initializer and preserves its statement as C#.
    /// </summary>
    private ExpressionNode ConvertArrayElement(ExpressionSyntax element)
    {
        var node = ConvertInPlace(element, always: true);
        return CalorEmitter.WritesInPlace(node)
            ? node
            : throw EscalateExpression(element, "array-element-block");
    }

    private ExpressionNode ConvertElementAccess(ElementAccessExpressionSyntax elementAccess)
    {
        var span = GetTextSpan(elementAccess);
        var array = ConvertExpression(elementAccess.Expression);

        // Multidimensional array access: grid[1, 2] has multiple arguments
        if (elementAccess.ArgumentList.Arguments.Count > 1)
        {
            _context.RecordFeatureUsage("multidim-array");
            var indices = elementAccess.ArgumentList.Arguments
                .Select(a => ConvertInPlace(a.Expression, always: true))
                .ToList();
            return new MultiDimArrayAccessNode(span, array, indices);
        }

        var index = ConvertInPlace(elementAccess.ArgumentList.Arguments[0].Expression, always: true);

        // Only use char-at when the target is a string literal (e.g. "hello"[0])
        // Default to §IDX (ArrayAccess) — array/list indexing is far more common
        if (elementAccess.Expression is LiteralExpressionSyntax literal
            && literal.IsKind(SyntaxKind.StringLiteralExpression))
        {
            _context.RecordFeatureUsage("native-char-op");
            return new CharOperationNode(span, CharOp.CharAt, new List<ExpressionNode> { array, index });
        }

        return new ArrayAccessNode(span, array, index);
    }

    private LambdaExpressionNode ConvertLambdaExpression(LambdaExpressionSyntax lambda)
    {
        _context.RecordFeatureUsage("lambda");

        // The inferred delegate's Invoke metadata includes defaults even when every call supplies a value.
        if (lambda is ParenthesizedLambdaExpressionSyntax parenLambda
            && parenLambda.ParameterList.Parameters.Any(parameter => parameter.Default != null))
            throw EscalateExpression(lambda, "default-lambda-parameter");

        var id = _context.GenerateId("lam");
        var parameters = new List<LambdaParameterNode>();
        var isAsync = lambda.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword);
        var isStatic = lambda.Modifiers.Any(SyntaxKind.StaticKeyword);

        switch (lambda)
        {
            case SimpleLambdaExpressionSyntax simple:
                parameters.Add(new LambdaParameterNode(
                    GetTextSpan(simple.Parameter),
                    simple.Parameter.Identifier.Text,
                    TryInferLambdaParameterType(simple.Parameter)
                        ?? TryInferLambdaParameterTypeFromDelegate(lambda, 0, 1)));
                break;

            case ParenthesizedLambdaExpressionSyntax paren:
                var parenParams = paren.ParameterList.Parameters;
                for (var i = 0; i < parenParams.Count; i++)
                {
                    var param = parenParams[i];
                    var typeName = param.Type != null
                        ? TypeMapper.CSharpToCalor(param.Type.ToString())
                        : TryInferLambdaParameterType(param)
                            ?? TryInferLambdaParameterTypeFromDelegate(lambda, i, parenParams.Count);
                    parameters.Add(new LambdaParameterNode(
                        GetTextSpan(param),
                        param.Identifier.Text,
                        typeName));
                }
                break;
        }

        ExpressionNode? exprBody = null;
        List<StatementNode>? stmtBody = null;

        if (lambda.ExpressionBody != null)
        {
            // Check if expression body is an assignment (e.g., x => obj.Prop = x)
            if (lambda.ExpressionBody is AssignmentExpressionSyntax lambdaAssign)
            {
                // The contextual delegate may require the assignment's value;
                // without certifying that context, retain the complete C# lambda.
                if (IsTupleAssignment(lambdaAssign))
                    throw EscalateExpression(lambdaAssign, "tuple-deconstruction");
                // #1677: `Func<int, int> f = n => S += n` returns the assigned value; the statement
                // lowering below has none, so the lambda stays C#.
                if (LambdaReturnsValue(lambda) == true)
                    throw EscalateExpression(lambdaAssign, "embedded-assignment");
                // #1632 audit: what the assignment hoists runs inside the lambda, on each call,
                // not once where the lambda is created.
                var enclosing = new List<StatementNode>(_pendingStatements);
                _pendingStatements.Clear();
                try
                {
                    // #1633 audit (Codex round 1): `x => total += x` kept no operator and became
                    // `total = x`. Every kind goes through the statement lowering; an unmapped
                    // compound operator (>>>=) keeps the lambda as C#.
                    var compound = MapCompoundAssignmentOperator(lambdaAssign.Kind());
                    if (compound == null && !lambdaAssign.IsKind(SyntaxKind.SimpleAssignmentExpression))
                        throw EscalateExpression(lambdaAssign, "unsupported-compound-assignment");
                    var assignment = ConvertAssignmentStatement(lambdaAssign, lambdaAssign.Left, compound,
                        lambdaAssign.Right, GetTextSpan(lambdaAssign));
                    stmtBody = new List<StatementNode>(_pendingStatements) { assignment };
                }
                finally
                {
                    _pendingStatements.Clear();
                    _pendingStatements.AddRange(enclosing);
                }
            }
            else if (lambda.ExpressionBody is PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax
                && lambda.ExpressionBody.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression
                    or SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                && LambdaReturnsValue(lambda) == false)
            {
                // #1677: `() => Point.S++` for a void delegate is an increment statement. As a value
                // it became `return _pre` (CS8030), and a prefix form a bare expression (CS0201).
                var update = lambda.ExpressionBody;
                var operand = update is PostfixUnaryExpressionSyntax post ? post.Operand : ((PrefixUnaryExpressionSyntax)update).Operand;
                var increment = update.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PreIncrementExpression;
                var enclosing = new List<StatementNode>(_pendingStatements);
                _pendingStatements.Clear();
                try
                {
                    var statement = ConvertAssignmentStatement(update, operand,
                        increment ? CompoundAssignmentOperator.Add : CompoundAssignmentOperator.Subtract,
                        null, GetTextSpan(update));
                    stmtBody = new List<StatementNode>(_pendingStatements) { statement };
                }
                finally
                {
                    _pendingStatements.Clear();
                    _pendingStatements.AddRange(enclosing);
                }
            }
            else
            {
                // Save/restore _pendingStatements so chains inside the lambda body
                // don't hoist temp binds outside the lambda scope.
                var savedPending = new List<StatementNode>(_pendingStatements);
                _pendingStatements.Clear();
                try
                {
                    exprBody = ConvertExpression(lambda.ExpressionBody);

                    if (exprBody is NewExpressionNode { Initializers.Count: > 0 } creation
                        && creation.Initializers.Any(initializer =>
                            initializer.Value is LambdaExpressionNode { StatementBody: not null }))
                    {
                        var syntax = StripParentheses(lambda.ExpressionBody) as BaseObjectCreationExpressionSyntax;
                        if (_pendingStatements.Count != 0
                            || syntax?.Initializer == null
                            || _semanticModel == null || syntax.SyntaxTree != _semanticModel.SyntaxTree
                            || _semanticModel.GetTypeInfo(syntax).Type is not { IsReferenceType: true }
                            || !syntax.Initializer.Expressions.All(initializer =>
                                initializer is AssignmentExpressionSyntax { Left: IdentifierNameSyntax } assignment
                                && IsInertInitializerMember(_semanticModel.GetSymbolInfo(assignment.Left).Symbol)
                                && _semanticModel.GetSymbolInfo(assignment.Left).Symbol is not
                                    (IPropertySymbol { SetMethod.IsInitOnly: true } or
                                     IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })))
                        {
                            throw EscalateExpression(lambda.ExpressionBody, "initializer-interop", preserveMember: true);
                        }
                        // Construct first, then evaluate each value and assign in source
                        // order. A block closure must stay inside its enclosing callback.
                        var name = _context.GenerateId("_new", creation.TypeName);
                        var target = new ReferenceNode(creation.Span, name);
                        _pendingStatements.Add(new BindStatementNode(creation.Span, name, null, false,
                            new NewExpressionNode(creation.Span, creation.TypeName, creation.TypeArguments,
                                creation.Arguments, [], creation.TypeNameSpan, creation.TypeReference,
                                creation.ArgumentNames), new AttributeCollection()));
                        foreach (var initializer in creation.Initializers)
                            _pendingStatements.Add(new AssignmentStatementNode(creation.Span,
                                new FieldAccessNode(creation.Span, target, initializer.PropertyName),
                                initializer.Value));
                        exprBody = target;
                    }

                    // If the expression body produced pending statements (e.g., chain hoisting),
                    // convert the expression body to a statement body with those binds prepended.
                    if (_pendingStatements.Count > 0)
                    {
                        stmtBody = new List<StatementNode>(_pendingStatements);
                        if (LambdaReturnsValue(lambda) == false)
                        {
                            if (exprBody is not ReferenceNode)
                                stmtBody.Add(new ExpressionStatementNode(exprBody.Span, exprBody));
                        }
                        else
                        {
                            stmtBody.Add(new ReturnStatementNode(exprBody.Span, exprBody));
                        }
                        exprBody = null;
                    }
                }
                finally
                {
                    _pendingStatements.Clear();
                    _pendingStatements.AddRange(savedPending);
                }
            }
        }
        else if (lambda.Body is BlockSyntax block)
        {
            stmtBody = ConvertFunctionBlock(block);
        }

        var converted = new LambdaExpressionNode(
            GetTextSpan(lambda),
            id,
            parameters,
            effects: null,
            isAsync,
            exprBody,
            stmtBody,
            new AttributeCollection(),
            isStatic);
        if (exprBody == null)
            _blockLambdaSyntax[converted] = lambda;
        return converted;
    }

    // #1677: whether the lambda's delegate returns a value; null when that is not known (no
    // semantic model, or a target type that does not resolve).
    private bool? LambdaReturnsValue(LambdaExpressionSyntax lambda)
    {
        if (_semanticModel == null || lambda.SyntaxTree != _semanticModel.SyntaxTree)
            return null;
        // The delegate the lambda converts to, not the lambda's own inferred signature: with an
        // unresolved target type, Roslyn infers a return type from the body.
        if (_semanticModel.GetTypeInfo(lambda).ConvertedType is not INamedTypeSymbol
            {
                TypeKind: TypeKind.Delegate, DelegateInvokeMethod: { } invoke
            } || invoke.ReturnType.TypeKind == TypeKind.Error)
            return null;
        if (invoke.ReturnsVoid)
            return false;
        // An async lambda returning a non-generic Task or ValueTask has no value either.
        return !(lambda.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword) && invoke.ReturnType is INamedTypeSymbol
        {
            IsGenericType: false, Name: "Task" or "ValueTask",
            ContainingNamespace: { Name: "Tasks", ContainingNamespace.Name: "Threading" },
        });
    }

    /// <summary>
    /// The block body of a lambda or anonymous method. #1677: ConvertBlock starts each statement
    /// with no pending hoists, so the hoists the enclosing statement made before reaching the
    /// lambda are set aside and restored; they used to be dropped, leaving an undeclared temp.
    /// </summary>
    private List<StatementNode> ConvertFunctionBlock(BlockSyntax block)
    {
        var enclosing = new List<StatementNode>(_pendingStatements);
        _pendingStatements.Clear();
        try
        {
            return WithBodyReassignments(block, () => ConvertBlock(block)).ToList(); // #1550 review round 3
        }
        finally
        {
            _pendingStatements.Clear();
            _pendingStatements.AddRange(enclosing);
        }
    }

    /// <summary>
    /// Converts a C# <c>delegate { ... }</c> anonymous method expression to a Calor lambda.
    /// </summary>
    private ExpressionNode ConvertAnonymousMethodExpression(AnonymousMethodExpressionSyntax anonMethod)
    {
        var span = GetTextSpan(anonMethod);
        var id = _context.GenerateId("lam");
        var isAsync = anonMethod.AsyncKeyword != default;
        var parameters = new List<LambdaParameterNode>();

        if (anonMethod.ParameterList != null)
        {
            foreach (var param in anonMethod.ParameterList.Parameters)
            {
                var typeName = param.Type != null
                    ? TypeMapper.CSharpToCalor(param.Type.ToString())
                    : "object";
                parameters.Add(new LambdaParameterNode(
                    GetTextSpan(param),
                    param.Identifier.Text,
                    typeName));
            }
        }

        List<StatementNode>? stmtBody = null;
        if (anonMethod.Body is BlockSyntax block)
        {
            stmtBody = ConvertFunctionBlock(block);
        }

        return new LambdaExpressionNode(
            span,
            id,
            parameters,
            effects: null,
            isAsync,
            expressionBody: null,
            stmtBody,
            new AttributeCollection(),
            isStatic: false);
    }

    private AwaitExpressionNode ConvertAwaitExpression(AwaitExpressionSyntax awaitExpr)
    {
        _context.RecordFeatureUsage("async-await");

        var awaited = ConvertExpression(awaitExpr.Expression);
        return new AwaitExpressionNode(GetTextSpan(awaitExpr), awaited, null);
    }

    /// <summary>
    /// 0.25 F2 (#906): converts an interpolated string while keeping its C# target type.
    /// The generated C# regenerates a <c>$"..."</c> literal, and C# re-applies target typing to
    /// it, so a target-typed literal is only safe while its position is unchanged. The
    /// converted type is therefore made explicit:
    /// <list type="bullet">
    /// <item><c>string</c>, <c>object</c> and other targets that receive the formatted string:
    /// native, unchanged.</item>
    /// <item><see cref="System.FormattableString"/> and <see cref="System.IFormattable"/>: native,
    /// wrapped in a cast to the target type. The cast keeps the overload C# selected (for example
    /// <c>Kind(FormattableString)</c> over <c>Kind(object)</c>) and gives Calor the real type
    /// instead of <c>str</c>.</item>
    /// <item>A custom <c>[InterpolatedStringHandler]</c> type: not representable. The enclosing
    /// statement or member is preserved as C# (or the conversion fails where preservation is off),
    /// keeping the call and its handler construction intact.</item>
    /// </list>
    /// Without a semantic model the literal converts as before and C# re-applies target typing.
    /// </summary>
    private ExpressionNode ConvertTargetTypedInterpolatedString(InterpolatedStringExpressionSyntax interpolated)
    {
        // `$"a{x}" + $"b{y}"` converts to a handler as ONE operand: check the whole chain.
        var root = InterpolationConversionRoot(interpolated);
        var target = InterpolationTargetType(root);
        if (target is { } handler && IsInterpolatedStringHandler(handler))
            throw EscalateExpression(root, "string-interpolation-handler");

        var isFormattable = target is { } candidate && IsFormattableTarget(candidate);
        // A FormattableString target with no holes cannot be written natively: the Calor string
        // has no holes, so the generated C# is a plain "..." literal, which does not convert.
        if (isFormattable && !interpolated.Contents.OfType<InterpolationSyntax>().Any())
            throw EscalateExpression(interpolated, "string-interpolation-formattable-constant");

        var converted = ConvertInterpolatedString(interpolated);
        if (!isFormattable || target is not { } formattable)
            _context.RecordFeatureUsage("string-interpolation-to-string");
        else
        {
            _context.RecordFeatureUsage("string-interpolation-formattable");
            return new TypeOperationNode(GetTextSpan(interpolated), TypeOp.Cast, converted,
                TypeMapper.CSharpToCalor(formattable.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
        }

        return converted;
    }

    private static ExpressionSyntax InterpolationConversionRoot(ExpressionSyntax expression)
    {
        while (expression.Parent is ParenthesizedExpressionSyntax or BinaryExpressionSyntax
               {
                   RawKind: (int)SyntaxKind.AddExpression
               } && IsInterpolationChain((ExpressionSyntax)expression.Parent))
        {
            expression = (ExpressionSyntax)expression.Parent;
        }
        return expression;
    }

    private static bool IsInterpolationChain(ExpressionSyntax expression) => expression switch
    {
        InterpolatedStringExpressionSyntax => true,
        ParenthesizedExpressionSyntax parenthesized => IsInterpolationChain(parenthesized.Expression),
        BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } add =>
            IsInterpolationChain(add.Left) && IsInterpolationChain(add.Right),
        _ => false
    };

    private ITypeSymbol? InterpolationTargetType(ExpressionSyntax interpolated)
    {
        if (_semanticModel == null || interpolated.SyntaxTree != _semanticModel.SyntaxTree)
            return null;
        var type = _semanticModel.GetTypeInfo(interpolated, _cancellationToken).ConvertedType;
        return type is null or { TypeKind: TypeKind.Error } ? null : type;
    }

    private static bool IsInterpolatedStringHandler(ITypeSymbol type) =>
        type.GetAttributes().Any(attribute =>
            attribute.AttributeClass?.ToDisplayString()
                == "System.Runtime.CompilerServices.InterpolatedStringHandlerAttribute");

    private static bool IsFormattableTarget(ITypeSymbol type) =>
        type.ToDisplayString() is "System.FormattableString" or "System.IFormattable";

    private InterpolatedStringNode ConvertInterpolatedString(InterpolatedStringExpressionSyntax interpolated)
    {
        var parts = new List<InterpolatedStringPartNode>();

        foreach (var content in interpolated.Contents)
        {
            switch (content)
            {
                case InterpolatedStringTextSyntax text:
                    parts.Add(new InterpolatedStringTextNode(
                        GetTextSpan(text),
                        NormalizeInterpolatedText(
                            text.TextToken.ValueText,
                            interpolated.StringStartToken.Text)));
                    break;

                case InterpolationSyntax interp:
                    var formatSpec = interp.FormatClause?.FormatStringToken.Text;
                    // The generated C# is a regular $"..." literal; a format clause from a
                    // verbatim or raw string whose text differs from its value (a backslash)
                    // would be re-read with escapes. Keep the whole expression as C#.
                    if (formatSpec != null
                        && formatSpec.Contains('\\')
                        && (interpolated.StringStartToken.Text.Contains('@')
                            || interpolated.StringStartToken.Text.Contains("\"\"\"", StringComparison.Ordinal)))
                        throw EscalateExpression(interpolated, "string-interpolation-hole");
                    var alignmentClause = interp.AlignmentClause?.Value.ToString();
                    // 0.25 F2 (#906): the hole stays in place. Hoisting a hole that contains a
                    // string literal into a temporary (the pre-0.25 workaround for nested quotes,
                    // which the lexer now scans) evaluated it before every earlier operand of the
                    // enclosing statement and outside any enclosing conditional.
                    // A hole outside the native subset is kept as its original C# text (§CS{...}),
                    // reported as interop, rather than mixing C# and Calor syntax in one hole.
                    var scalarLiteral = (interp.Expression.IsKind(SyntaxKind.NullLiteralExpression)
                        || interp.Expression is DefaultExpressionSyntax
                        {
                            Type: PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.BoolKeyword }
                        }) && !HasInterpolationHoleComment(interp.Expression);
                    var interpExpr = scalarLiteral || IsNativeHole(interp.Expression)
                        ? ConvertExpression(interp.Expression)
                        : PreserveInterpolationHole(interp.Expression);
                    parts.Add(new InterpolatedStringExpressionNode(
                        GetTextSpan(interp),
                        interpExpr,
                        formatSpec,
                        alignmentClause));
                    break;
            }
        }

        return new InterpolatedStringNode(GetTextSpan(interpolated), parts);
    }

    /// <summary>
    /// 0.25 F2 (#906): the hole shapes that convert to Calor and reparse with the same meaning.
    /// The Calor emitter writes calls inside holes in C# call form (<c>Tag(x)</c>) and the parser
    /// lifts them back to calls, so a call must have a dotted-name target and positional
    /// arguments; operators are written in Calor prefix form, so their operands must not be calls.
    /// </summary>
    private static bool IsNativeHole(ExpressionSyntax expression) =>
        IsNativeHoleOperand(expression)
        || expression is InvocationExpressionSyntax call && IsNativeHoleCall(call);

    private static bool IsNativeHoleCall(InvocationExpressionSyntax call) =>
        IsDottedName(call.Expression)
        && call.Expression.ToString() != "nameof"
        && call.ArgumentList.Arguments.All(argument =>
            argument.NameColon == null
            && argument.RefKindKeyword.IsKind(SyntaxKind.None)
            && (IsNativeHoleArgument(argument.Expression)
                || argument.Expression is InvocationExpressionSyntax nested && IsNativeHoleCall(nested)));

    /// <summary>
    /// An argument of a C#-form hole call must read back through the parser's call lifting
    /// (Parser.TryLiftInterpolationCall): a null literal or a member access on a non-name
    /// (<c>typeof(T).Name</c>) does not, and would leave Calor syntax inside raw C#.
    /// </summary>
    private static bool IsNativeHoleArgument(ExpressionSyntax expression) =>
        expression is not LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression }
        && (expression is not MemberAccessExpressionSyntax member || IsDottedName(member))
        && IsNativeHoleOperand(expression);

    private static bool IsNativeHoleOperand(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax => true,
        MemberAccessExpressionSyntax member => IsDottedName(member)
            || member is { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression, Expression: TypeOfExpressionSyntax },
        TypeOfExpressionSyntax => true,
        SizeOfExpressionSyntax => true,
        ElementAccessExpressionSyntax element => IsNativeHole(element.Expression)
            && element.ArgumentList.Arguments.All(argument =>
                argument.NameColon == null
                && argument.RefKindKeyword.IsKind(SyntaxKind.None)
                && IsNativeHole(argument.Expression)),
        // nameof(x) converts to a NameOfExpressionNode, a compile-time string.
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } nameOf =>
            nameOf.ArgumentList.Arguments.Count == 1,
        // Numeric literals only as int or a double with a fractional part: the Calor emitter writes other numeric types as
        // typed literals (DEC:1.5, LONG:1), which read as named arguments inside a C#-form call,
        // and writes an integral double (2.0) as "2".
        LiteralExpressionSyntax literal => literal.Token.Value is int
            || literal.Token.Value is double number
                && System.Text.RegularExpressions.Regex.IsMatch(
                    number.ToString(System.Globalization.CultureInfo.InvariantCulture), @"^\d+\.\d+$")
            || literal.Token.Kind() is SyntaxKind.CharacterLiteralToken or SyntaxKind.TrueKeyword
                or SyntaxKind.FalseKeyword
            || literal.Token.IsKind(SyntaxKind.StringLiteralToken) && !literal.Token.Text.StartsWith('@'),
        ParenthesizedExpressionSyntax parenthesized => IsNativeHoleOperand(parenthesized.Expression),
        BinaryExpressionSyntax binary => binary.Kind() is not (SyntaxKind.AsExpression or SyntaxKind.IsExpression
                or SyntaxKind.CoalesceExpression)
            && IsNativeHoleOperand(binary.Left) && IsNativeHoleOperand(binary.Right),
        PrefixUnaryExpressionSyntax unary => unary.Kind() is SyntaxKind.UnaryMinusExpression
                or SyntaxKind.UnaryPlusExpression or SyntaxKind.LogicalNotExpression
                or SyntaxKind.BitwiseNotExpression
            && IsNativeHoleOperand(unary.Operand),
        _ => false
    };

    private static bool IsDottedName(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax => true,
        MemberAccessExpressionSyntax
        {
            RawKind: (int)SyntaxKind.SimpleMemberAccessExpression,
            Name: IdentifierNameSyntax
        } member => IsDottedName(member.Expression),
        _ => false
    };

    private static bool HasInterpolationHoleComment(ExpressionSyntax expression) =>
        expression.DescendantTrivia().Any(trivia =>
            trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia
                or SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia);

    // 0.30 retired inline raw C# holes (§CS{...}); a hole with no native form keeps the
    // containing member as C#.
    private ExpressionNode PreserveInterpolationHole(ExpressionSyntax expression)
        => throw EscalateExpression(expression, "string-interpolation-hole");

    private static string NormalizeInterpolatedText(string text, string startToken)
    {
        if (startToken.Contains("\"\"\"", StringComparison.Ordinal))
            return text;

        return text
            .Replace("{{", "{", StringComparison.Ordinal)
            .Replace("}}", "}", StringComparison.Ordinal);
    }

    private ExpressionNode ConvertConditionalAccess(ConditionalAccessExpressionSyntax condAccess)
    {
        _context.RecordFeatureUsage("null-conditional");

        if (!IsSupportedConditionalTail(condAccess.WhenNotNull) ||
            condAccess.Expression.DescendantNodesAndSelf().OfType<ParenthesizedExpressionSyntax>()
                .Any(parentheses => parentheses.DescendantNodes().OfType<ConditionalAccessExpressionSyntax>().Any()))
            return PreserveConditionalOperand(condAccess, "conditional-access-shape");

        return ConvertConditionalTail(ConvertExpression(condAccess.Expression), condAccess.WhenNotNull);
    }

    private static bool IsSupportedConditionalTail(ExpressionSyntax expression) => expression switch
    {
        MemberBindingExpressionSyntax { Name: IdentifierNameSyntax } => true,
        InvocationExpressionSyntax invocation =>
            IsSupportedConditionalTail(invocation.Expression) &&
            invocation.ArgumentList.Arguments.All(argument =>
                argument.NameColon == null && argument.RefKindKeyword.IsKind(SyntaxKind.None)),
        MemberAccessExpressionSyntax { Name: IdentifierNameSyntax } member =>
            IsSupportedConditionalTail(member.Expression),
        ConditionalAccessExpressionSyntax conditional =>
            IsSupportedConditionalTail(conditional.Expression) &&
            IsSupportedConditionalTail(conditional.WhenNotNull),
        _ => false
    };

    private ExpressionNode ConvertConditionalTail(ExpressionNode receiver, ExpressionSyntax expression)
    {
        var span = GetTextSpan(expression);
        return expression switch
        {
            MemberBindingExpressionSyntax member =>
                new NullConditionalNode(span, receiver, member.Name.Identifier.ValueText),
            InvocationExpressionSyntax invocation =>
                new ExpressionCallNode(span, ConvertConditionalTail(receiver, invocation.Expression),
                    invocation.ArgumentList.Arguments.Select(argument =>
                        ConvertExpression(argument.Expression)).ToList()),
            MemberAccessExpressionSyntax member =>
                new FieldAccessNode(span, ConvertConditionalTail(receiver, member.Expression),
                    member.Name.Identifier.ValueText),
            ConditionalAccessExpressionSyntax conditional =>
                ConvertConditionalTail(ConvertConditionalTail(receiver, conditional.Expression),
                    conditional.WhenNotNull),
            _ => throw new InvalidOperationException("Conditional tail must be checked before conversion")
        };
    }

    private IReadOnlyList<TypeParameterNode> ConvertTypeParameters(
        TypeParameterListSyntax? typeParamList,
        SyntaxList<TypeParameterConstraintClauseSyntax>? constraintClauses = null)
    {
        if (typeParamList == null)
            return Array.Empty<TypeParameterNode>();
        if (typeParamList.Parameters.Any(parameter => parameter.AttributeLists.Count > 0))
            throw EscalateExpression(typeParamList, "attributes");

        _context.RecordFeatureUsage("generics");

        // Build a map of type parameter name -> constraints
        var constraintMap = new Dictionary<string, List<TypeConstraintNode>>();
        if (constraintClauses.HasValue)
        {
            foreach (var clause in constraintClauses.Value)
            {
                var paramName = clause.Name.Identifier.Text;
                var constraints = new List<TypeConstraintNode>();

                foreach (var constraint in clause.Constraints)
                {
                    var constraintNode = ConvertTypeConstraint(constraint);
                    if (constraintNode != null)
                    {
                        constraints.Add(constraintNode);
                    }
                }

                if (constraints.Count > 0)
                {
                    constraintMap[paramName] = constraints;
                    _context.RecordFeatureUsage("generic-constraints");
                }
            }
        }

        return typeParamList.Parameters
            .Select(p =>
            {
                var variance = p.VarianceKeyword.IsKind(SyntaxKind.OutKeyword) ? Ast.VarianceKind.Out
                    : p.VarianceKeyword.IsKind(SyntaxKind.InKeyword) ? Ast.VarianceKind.In
                    : Ast.VarianceKind.None;
                return new TypeParameterNode(
                    GetTextSpan(p),
                    p.Identifier.Text,
                    constraintMap.TryGetValue(p.Identifier.Text, out var constraints)
                        ? constraints
                        : Array.Empty<TypeConstraintNode>(),
                    variance);
            })
            .ToList();
    }

    private TypeConstraintNode? ConvertTypeConstraint(TypeParameterConstraintSyntax constraint)
    {
        var span = GetTextSpan(constraint);
        var text = System.Text.RegularExpressions.Regex.Replace(
            constraint.ToString(),
            @"\s+",
            " ").Trim();

        if (text == "class?")
            return new TypeConstraintNode(span, TypeConstraintKind.ClassNullable);
        if (text == "unmanaged")
            return new TypeConstraintNode(span, TypeConstraintKind.Unmanaged);
        if (text == "default")
            return new TypeConstraintNode(span, TypeConstraintKind.Default);
        if (text == "allows ref struct")
            return new TypeConstraintNode(span, TypeConstraintKind.AllowsRefStruct);

        return constraint switch
        {
            ClassOrStructConstraintSyntax classOrStruct =>
                classOrStruct.ClassOrStructKeyword.IsKind(SyntaxKind.ClassKeyword)
                    ? new TypeConstraintNode(span, TypeConstraintKind.Class)
                    : new TypeConstraintNode(span, TypeConstraintKind.Struct),

            ConstructorConstraintSyntax =>
                new TypeConstraintNode(span, TypeConstraintKind.New),

            // C# 8+ 'notnull' constraint: where T : notnull
            // In Roslyn, this comes through as TypeConstraintSyntax with type text "notnull"
            TypeConstraintSyntax typeConstraint when typeConstraint.Type.ToString() == "notnull" =>
                new TypeConstraintNode(span, TypeConstraintKind.NotNull),

            TypeConstraintSyntax typeConstraint =>
                new TypeConstraintNode(span, TypeConstraintKind.TypeName,
                    System.Text.RegularExpressions.Regex.Replace(
                        typeConstraint.Type.ToString(), @"\s+", " ").Trim()),

            DefaultConstraintSyntax =>
                new TypeConstraintNode(span, TypeConstraintKind.Default),

            _ => null
        };
    }

    private IReadOnlyList<ParameterNode> ConvertParameters(ParameterListSyntax paramList)
    {
        // #943 (D1 RO-UNS-1, RO-NULL-3/4): by-reference parameter shapes outside the native slice.
        if (paramList.Parameters.FirstOrDefault(IsUnsupportedByReferenceParameter) is { } unsupported)
        {
            // A member with a non-native local function reports that (#777, #847) first, as before.
            if (paramList.Parent?.DescendantNodes().OfType<LocalFunctionStatementSyntax>()
                    .FirstOrDefault(local => !IsNativeLocalFunction(local)) is { } local)
                throw EscalateExpression(local, "local-function");
            throw EscalateExpression(unsupported, "ref-parameter");
        }
        return paramList.Parameters
            .Select(p =>
            {
                var modifier = ParameterModifier.None;
                if (p.Modifiers.Any(SyntaxKind.ThisKeyword)) modifier |= ParameterModifier.This;
                if (p.Modifiers.Any(SyntaxKind.RefKeyword)) modifier |= ParameterModifier.Ref;
                if (p.Modifiers.Any(SyntaxKind.OutKeyword)) modifier |= ParameterModifier.Out;
                if (p.Modifiers.Any(SyntaxKind.InKeyword)) modifier |= ParameterModifier.In;
                if (p.Modifiers.Any(SyntaxKind.ParamsKeyword)) modifier |= ParameterModifier.Params;
                ExpressionNode? defaultValue = null;
                if (p.Default != null)
                {
                    defaultValue = ConvertExpression(p.Default.Value);
                    _context.RecordFeatureUsage("default-parameter");
                }
                var paramAttrs = ConvertAttributes(p.AttributeLists);
                var parameter = new ParameterNode(
                    GetTextSpan(p),
                    p.Identifier.ValueText,
                    p.Type == null
                        ? "any"
                        : MapDeclarationType(p.Type),
                    modifier,
                    new AttributeCollection(),
                    paramAttrs,
                    defaultValue);
                MarkSemanticCallback(parameter, p.Type, isParams: modifier.HasFlag(ParameterModifier.Params));
                return parameter;
            })
            .ToList();
    }

    /// <summary>
    /// #1647: records a callback position whose type the original compilation resolves to a
    /// delegate. Effect-row synthesis rows the delegate spellings it can see in the module, but a
    /// delegate declared in another file (MediatR's <c>RequestHandlerDelegate</c>) is visible only
    /// here, through the project's semantic model. A recorded position that synthesis leaves
    /// without a row gets <c>! unknown</c>; otherwise the project build rejects it (Calor0407).
    /// The build binder also treats a <c>params</c> array of delegates as a callback position
    /// (Serilog's <c>FallbackChain</c>), which synthesis does not.
    /// </summary>
    private T MarkSemanticCallback<T>(T node, TypeSyntax? type, bool isParams = false) where T : AstNode
    {
        if (type == null || _semanticModel == null
            || !ReferenceEquals(type.SyntaxTree, _semanticModel.SyntaxTree))
            return node;
        var symbol = _semanticModel.GetTypeInfo(type).Type;
        if (isParams && symbol is IArrayTypeSymbol array)
            symbol = array.ElementType;
        if (symbol is INamedTypeSymbol { TypeKind: TypeKind.Delegate })
            _context.SemanticCallbackPositions.Add(node);
        return node;
    }

    /// <summary>
    /// Gets the source text for an enum member's value, preserving hex notation and other
    /// literal representations that would be lost by calling Value.ToString().
    /// </summary>
    private static string? GetEnumMemberValueText(EqualsValueClauseSyntax? equalsValue)
    {
        if (equalsValue == null)
            return null;

        // Use source text for literals to preserve hex notation (0xFF vs 255)
        if (equalsValue.Value is LiteralExpressionSyntax literal)
            return literal.Token.Text;

        // For compound expressions (bitwise OR, shifts, etc.), use ToString()
        // Strip global:: prefix which the parser doesn't handle
        return equalsValue.Value.ToString().Replace("global::", "");
    }

    private static Visibility GetVisibility(SyntaxTokenList modifiers)
    {
        if (modifiers.Any(SyntaxKind.PublicKeyword))
            return Visibility.Public;
        // Check compound modifiers before individual ones
        if (modifiers.Any(SyntaxKind.PrivateKeyword) && modifiers.Any(SyntaxKind.ProtectedKeyword))
            return Visibility.PrivateProtected;
        if (modifiers.Any(SyntaxKind.ProtectedKeyword) && modifiers.Any(SyntaxKind.InternalKeyword))
            return Visibility.ProtectedInternal;
        if (modifiers.Any(SyntaxKind.InternalKeyword))
            return Visibility.Internal;
        if (modifiers.Any(SyntaxKind.ProtectedKeyword))
            return Visibility.Protected;
        return Visibility.Private;
    }

    private static Visibility GetVisibility(SyntaxTokenList modifiers, Visibility defaultVisibility)
    {
        if (modifiers.Any(SyntaxKind.PublicKeyword))
            return Visibility.Public;
        // Check compound modifiers before individual ones
        if (modifiers.Any(SyntaxKind.PrivateKeyword) && modifiers.Any(SyntaxKind.ProtectedKeyword))
            return Visibility.PrivateProtected;
        if (modifiers.Any(SyntaxKind.ProtectedKeyword) && modifiers.Any(SyntaxKind.InternalKeyword))
            return Visibility.ProtectedInternal;
        if (modifiers.Any(SyntaxKind.InternalKeyword))
            return Visibility.Internal;
        if (modifiers.Any(SyntaxKind.ProtectedKeyword))
            return Visibility.Protected;
        if (modifiers.Any(SyntaxKind.PrivateKeyword))
            return Visibility.Private;
        return defaultVisibility;
    }

    // #1173 — the converter no longer walks the converted body to guess its own
    // §E rows. That walker was a second, independently maintained copy of the
    // compiler's effect inference, and the two drifted: it never visited a
    // foreach's collection, a §USE resource, or a lambda body, so the converter
    // wrote "pure" over bodies that allocate. Rows are now derived from the
    // inference that later checks them — see
    // CSharpToCalorConverter.SynthesizeEffectRows and
    // EffectEnforcementPass.SynthesizeDeclaredRows.

    // --- Unsafe/Low-Level conversions ---

    // 0.30: native Calor has no stackalloc, address-of or dereference form yet (the retired
    // §SALLOC/§ADDR/§DEREF had no native successor), so the containing member stays C#.
    private ExpressionNode ConvertStackAllocExpression(StackAllocArrayCreationExpressionSyntax stackAlloc)
        => throw EscalateExpression(stackAlloc, "stackalloc");

    private ExpressionNode ConvertImplicitStackAllocExpression(ImplicitStackAllocArrayCreationExpressionSyntax implicitStackAlloc)
        => throw EscalateExpression(implicitStackAlloc, "stackalloc");

    private ExpressionNode ConvertSizeOfExpression(SizeOfExpressionSyntax sizeOf)
    {
        _context.RecordFeatureUsage("unsafe");
        var typeName = TypeMapper.CSharpToCalor(sizeOf.Type.ToString());
        return new SizeOfNode(GetTextSpan(sizeOf), typeName);
    }

    private ExpressionNode ConvertAddressOfExpression(PrefixUnaryExpressionSyntax addrOf)
        => throw EscalateExpression(addrOf, "pointer");

    private ExpressionNode ConvertPointerDereferenceExpression(PrefixUnaryExpressionSyntax deref)
        => throw EscalateExpression(deref, "pointer");

    private StatementNode ConvertUnsafeStatement(UnsafeStatementSyntax unsafeStmt)
    {
        _context.RecordFeatureUsage("unsafe");
        var id = _context.GenerateId("unsafe");
        var body = ConvertBlock(unsafeStmt.Block);
        return new UnsafeBlockNode(GetTextSpan(unsafeStmt), id, body);
    }

    private StatementNode ConvertFixedStatement(FixedStatementSyntax fixedStmt)
    {
        _context.RecordFeatureUsage("fixed");
        var id = _context.GenerateId("fixed");

        // Parse the declaration from fixed (type* name = expr)
        var decl = fixedStmt.Declaration;
        var pointerType = TypeMapper.CSharpToCalor(decl.Type.ToString());
        var variable = decl.Variables[0];
        var pointerName = variable.Identifier.Text;
        var initializer = variable.Initializer != null
            ? ConvertExpression(variable.Initializer.Value)
            : new ReferenceNode(GetTextSpan(fixedStmt), "null");

        var body = ConvertEmbeddedStatement(fixedStmt.Statement);

        return new FixedStatementNode(GetTextSpan(fixedStmt), id, pointerName, pointerType, initializer, body);
    }

    // --- Multidimensional array conversions ---

    private ExpressionNode ConvertMultiDimArrayCreation(ArrayCreationExpressionSyntax arrayCreation, int rank)
        => ConvertMultiDimArray(arrayCreation.Type, arrayCreation.Initializer, GetTextSpan(arrayCreation), rank,
            hasWrittenSizes: true);

    private ExpressionNode ConvertMultiDimArray(
        ArrayTypeSyntax arrayType, InitializerExpressionSyntax? arrayInitializer, TextSpan span, int rank,
        bool hasWrittenSizes = false)
    {
        _context.RecordFeatureUsage("multidim-array");
        var id = _context.GenerateId("arr2d");
        var name = _context.GenerateId("arr2d");
        // Element type keeps any further rank specifiers (`new int[,][]` holds int[]).
        var elementType = TypeMapper.CSharpToCalor(arrayType.ElementType.ToString()
            + string.Concat(arrayType.RankSpecifiers.Skip(1).Select(spec => spec.ToString())));

        var dimensionSizes = new List<ExpressionNode>();
        var initializer = new List<IReadOnlyList<ExpressionNode>>();
        List<int>? nesting = null;

        if (arrayInitializer != null)
        {
            nesting = [];
            void Flatten(InitializerExpressionSyntax init, int level)
            {
                nesting.Add(init.Expressions.Count);
                if (level == rank - 1)
                {
                    if (init.Expressions.Any(element => element is InitializerExpressionSyntax))
                        throw new NotSupportedException("Multi-dimensional array initializer has excess nesting");
                    initializer.Add(init.Expressions.Select(ConvertArrayElement).ToList());
                    return;
                }
                foreach (var inner in init.Expressions)
                {
                    if (inner is not InitializerExpressionSyntax innerInit)
                        throw new NotSupportedException("Multi-dimensional array initializer is not rectangular");
                    Flatten(innerInit, level + 1);
                }
            }
            Flatten(arrayInitializer, 0);
        }
        if (hasWrittenSizes && arrayType.RankSpecifiers.Count > 0)
        {
            var rankSpec = arrayType.RankSpecifiers[0];
            if (rankSpec.Sizes.Any(size => size is not OmittedArraySizeExpressionSyntax)
                && rankSpec.Sizes.Any(size => size is OmittedArraySizeExpressionSyntax))
                throw new NotSupportedException("Multi-dimensional array creation has incomplete dimension sizes");
            foreach (var sizeExpr in rankSpec.Sizes)
            {
                if (sizeExpr is not OmittedArraySizeExpressionSyntax)
                    dimensionSizes.Add(ConvertInPlace(sizeExpr, always: true));
            }
        }

        return new MultiDimArrayCreationNode(span, id, name, elementType, rank, dimensionSizes, initializer,
            initializerNesting: nesting);
    }

    private static MethodModifiers GetMethodModifiers(SyntaxTokenList modifiers)
    {
        var result = MethodModifiers.None;

        if (modifiers.Any(SyntaxKind.VirtualKeyword))
            result |= MethodModifiers.Virtual;
        if (modifiers.Any(SyntaxKind.OverrideKeyword))
            result |= MethodModifiers.Override;
        if (modifiers.Any(SyntaxKind.AbstractKeyword))
            result |= MethodModifiers.Abstract;
        if (modifiers.Any(SyntaxKind.SealedKeyword))
            result |= MethodModifiers.Sealed;
        if (modifiers.Any(SyntaxKind.StaticKeyword))
            result |= MethodModifiers.Static;
        if (modifiers.Any(SyntaxKind.RequiredKeyword))
            result |= MethodModifiers.Required;
        if (modifiers.Any(SyntaxKind.PartialKeyword))
            result |= MethodModifiers.Partial;
        if (modifiers.Any(SyntaxKind.ExternKeyword))
            result |= MethodModifiers.Extern;
        if (modifiers.Any(SyntaxKind.UnsafeKeyword))
            result |= MethodModifiers.Unsafe;

        return result;
    }

    /// <summary>
    /// Unwraps Task/ValueTask types to get the underlying return type.
    /// Task&lt;T&gt; -> T, Task -> void, ValueTask&lt;T&gt; -> T, ValueTask -> void
    /// </summary>
    private static string UnwrapTaskType(string typeName)
    {
        if (typeName.StartsWith("Task<", StringComparison.Ordinal) && typeName.EndsWith(">"))
            return typeName.Substring(5, typeName.Length - 6);
        if (typeName == "Task")
            return "void";
        if (typeName.StartsWith("ValueTask<", StringComparison.Ordinal) && typeName.EndsWith(">"))
            return typeName.Substring(10, typeName.Length - 11);
        if (typeName == "ValueTask")
            return "void";
        return typeName;
    }

    private static TextSpan GetTextSpan(SyntaxNode node)
    {
        var lineSpan = node.GetLocation().GetLineSpan();
        return new TextSpan(
            node.SpanStart,
            node.Span.Length,
            lineSpan.StartLinePosition.Line + 1,
            lineSpan.StartLinePosition.Character + 1);
    }

    private static TextSpan GetTextSpan(SyntaxToken token)
    {
        var lineSpan = token.GetLocation().GetLineSpan();
        return new TextSpan(token.SpanStart, token.Span.Length,
            lineSpan.StartLinePosition.Line + 1, lineSpan.StartLinePosition.Character + 1);
    }

    private static TextSpan GetTextSpanAt(SyntaxTree tree, int position)
    {
        var text = tree.GetText();
        var boundedPosition = Math.Clamp(position, 0, text.Length);
        var line = text.Lines.GetLineFromPosition(boundedPosition);
        return new TextSpan(
            boundedPosition,
            0,
            line.LineNumber + 1,
            boundedPosition - line.Start + 1);
    }

    /// <summary>Truncates source text for warning/loss messages.</summary>
    private static string TruncateForMessage(string code)
        => code.Length > 80 ? code.Substring(0, 77) + "..." : code;

    /// <summary>
    /// Records an unsupported expression/pattern/operator and returns the
    /// escalation exception the caller must throw (#770/#774). The nearest
    /// enclosing complete boundary — a statement in C#-preserving modes, the
    /// containing member otherwise — catches it and preserves the original C#
    /// verbatim as §CSHARP interop, in ALL conversion modes. Unsupported
    /// expressions must never become parse-valid §ERR "TODO" poison or silent
    /// semantic substitutions inside otherwise-native output.
    /// </summary>
    private MemberInteropEscalationException EscalateExpression(
        SyntaxNode node, string featureName, bool preserveMember = false)
    {
        var lineSpan = node.GetLocation().GetLineSpan();
        var line = lineSpan.StartLinePosition.Line + 1;
        var suggestion = FeatureSupport.GetWorkaround(featureName);
        var code = TruncateForMessage(node.ToString());

        _context.RecordUnsupportedFeature(featureName, node.ToString(), line, suggestion);

        // Also populate the issues list so escalations are visible in conversion results
        if (_context.GracefulFallback)
        {
            _context.AddWarning(
                $"Unsupported feature [{featureName}] escalated to raw C# preservation of the containing member: {code}",
                feature: featureName, line: line, suggestion: suggestion);
        }

        return new MemberInteropEscalationException(featureName, line,
            $"Unsupported {featureName} escalated to containing member: {code}", preserveMember);
    }

    /// <summary>
    /// Unsupported-expression handler: escalates to the containing member (#770).
    /// Historical name kept for the many switch-arm call sites; it no longer
    /// returns a §ERR fallback node — it always throws.
    /// </summary>
    private ExpressionNode CreateFallbackExpression(SyntaxNode node, string featureName)
        => throw EscalateExpression(node, featureName);

    private RawCSharpNode PreserveRawStatement(
        TextSpan span, string code, string featureName, string reason, int? line = null,
        SyntaxNode? originalBoundary = null)
    {
        _context.RecordLoss(ConversionLossKind.InteropPreserved, featureName, reason, line);
        var loss = _context.Losses[^1];
        return _context.AssociatePreservation(new RawCSharpNode(span, code,
            new RawCSharpFrame(code, loss.Feature, loss.Description).ReasonMarker), originalBoundary);
    }

    /// <summary>
    /// Creates a fallback comment node for unsupported statements.
    /// Records the unsupported feature for explanation output.
    /// </summary>
    private StatementNode CreateFallbackStatement(SyntaxNode node, string featureName)
    {
        var lineSpan = node.GetLocation().GetLineSpan();
        var line = lineSpan.StartLinePosition.Line + 1;
        var suggestion = FeatureSupport.GetWorkaround(featureName);

        _context.RecordUnsupportedFeature(featureName, node.ToString(), line, suggestion);

        // Also populate the issues list so fallback nodes are visible in conversion results
        if (_context.GracefulFallback)
        {
            _context.AddWarning(
                $"Unsupported feature [{featureName}] replaced with fallback: {(node.ToString().Length > 80 ? node.ToString().Substring(0, 77) + "..." : node.ToString())}",
                feature: featureName, line: line, suggestion: suggestion);
        }

        // When PassthroughOnError is enabled, preserve raw C# instead of a TODO comment.
        if (_context.PassthroughOnError)
        {
            return PreserveRawStatement(GetTextSpan(node), node.ToFullString(), featureName,
                $"Statement preserved as raw C#: {TruncateForMessage(node.ToString())}", line, node);
        }

        _context.RecordLoss(ConversionLossKind.FallbackTodo, featureName,
            $"Statement replaced with TODO comment: {TruncateForMessage(node.ToString())}", line);
        return new FallbackCommentNode(GetTextSpan(node), node.ToString(), featureName, suggestion);
    }

    /// <summary>
    /// Creates a CSharpInteropBlockNode wrapping an unsupported member's source code.
    /// Used in Interop conversion mode.
    /// </summary>
    private CSharpInteropBlockNode CreateInteropBlock(SyntaxNode node, string? featureName, InteropMemberKind kind)
    {
        // #836 C1: preserving this node verbatim abandons its partial
        // conversion — discard any statements hoisted while converting it so
        // they don't leak into the next converted member's flush.
        _pendingStatements.Clear();

        // Use ToString() (without trivia) when the node lives inside a namespace.
        // ToFullString() can capture leading trivia that bleeds namespace context,
        // causing duplicate namespace wrappers since the module tag already provides one.
        var nodeForInterop = _context.PreserveDocumentationComments
            ? node
            : node.WithLeadingTrivia(node.GetLeadingTrivia().Where(trivia =>
                !trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
                && !trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)));
        string sourceCode;
        if ((_insideConditionalModuleRecovery
                || _insideMemberPreprocessorRecovery)
            && HasConditionalTrivia(nodeForInterop))
        {
            sourceCode = StripConditionalTrivia(
                nodeForInterop,
                _context.PreserveDocumentationComments);
        }
        else if (node.Parent is BaseNamespaceDeclarationSyntax)
        {
            var docs = _context.PreserveDocumentationComments
                ? string.Concat(node.GetLeadingTrivia()
                    .Where(trivia =>
                        trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
                        || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                    .Select(trivia => trivia.ToFullString()))
                : "";
            sourceCode = docs + nodeForInterop.ToString();
        }
        else if (nodeForInterop.GetLeadingTrivia().Any(t => t.IsDirective) ||
                 nodeForInterop.GetTrailingTrivia().Any(t => t.IsDirective))
        {
            // #836 C2: ToFullString() would capture preprocessor directive
            // trivia (e.g. the `#if` opening the active branch this member
            // sits in) WITHOUT its matching `#endif`, emitting a dangling
            // directive inside the §CSHARP block (CS1027 on re-compilation).
            // Keep doc comments, drop directive-bearing trivia.
            var docs = _context.PreserveDocumentationComments
                ? string.Concat(node.GetLeadingTrivia()
                    .Where(t =>
                        t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
                        || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                    .Select(t => t.ToFullString()))
                : "";
            sourceCode = docs + nodeForInterop.ToString();
        }
        else
        {
            sourceCode = nodeForInterop.ToFullString();
        }
        var lineSpan = node.GetLocation().GetLineSpan();
        var line = lineSpan.StartLinePosition.Line + 1;

        // Determine feature name from syntax kind if not provided
        featureName ??= FeatureSupport.GetMemberFallbackFeature(node.Kind());

        var reason = $"Unsupported {kind}: {(node.ToString().Length > 80 ? node.ToString().Substring(0, 77) + "..." : node.ToString())}";

        _context.RecordUnsupportedFeature(featureName, node.ToString(), line);
        _context.Stats.InteropBlocksEmitted++;
        _context.AddInfo($"C# interop block preserved for [{featureName}]", feature: featureName, line: line);
        _context.RecordLoss(ConversionLossKind.InteropPreserved, featureName,
            $"{kind} preserved as §CSHARP interop: {TruncateForMessage(node.ToString())}", line);

        var block = new CSharpInteropBlockNode(
            GetTextSpan(node),
            sourceCode,
            featureName,
            reason,
            kind);
        var namespaceIdentity = GetCurrentNamespaceIdentity();
        var namespaceScopeId = GetCurrentNamespaceScopeId();
        AssociateNamespace(
            block,
            namespaceIdentity,
            namespaceScopeId,
            GetSyntaxSymbolIdentity(node, namespaceIdentity));
        return _context.AssociatePreservation(block, node);
    }

    private static bool HasConditionalTrivia(SyntaxNode node)
        => node.DescendantTrivia(descendIntoTrivia: true)
            .Any(trivia => trivia.GetStructure() is
                IfDirectiveTriviaSyntax
                or ElifDirectiveTriviaSyntax
                or ElseDirectiveTriviaSyntax
                or EndIfDirectiveTriviaSyntax
                || trivia.IsKind(SyntaxKind.DisabledTextTrivia));

    private static string StripConditionalTrivia(
        SyntaxNode node,
        bool preserveDocumentationComments)
    {
        var rewritten = new ConditionalTriviaStripper(
            preserveDocumentationComments).Visit(node)
            ?? node;
        return rewritten.ToFullString();
    }

    private sealed class ConditionalTriviaStripper : CSharpSyntaxRewriter
    {
        private readonly bool _preserveDocumentationComments;

        public ConditionalTriviaStripper(bool preserveDocumentationComments)
        {
            _preserveDocumentationComments = preserveDocumentationComments;
        }

        public override SyntaxTrivia VisitTrivia(SyntaxTrivia trivia)
        {
            if (trivia.GetStructure() is IfDirectiveTriviaSyntax
                or ElifDirectiveTriviaSyntax
                or ElseDirectiveTriviaSyntax
                or EndIfDirectiveTriviaSyntax
                || trivia.IsKind(SyntaxKind.DisabledTextTrivia)
                || (!_preserveDocumentationComments
                    && (trivia.IsKind(
                            SyntaxKind.SingleLineDocumentationCommentTrivia)
                        || trivia.IsKind(
                            SyntaxKind.MultiLineDocumentationCommentTrivia))))
            {
                return default;
            }
            return base.VisitTrivia(trivia);
        }
    }

    private static string? GetSyntaxSymbolIdentity(
        SyntaxNode node,
        string namespaceIdentity)
    {
        if (node is not MemberDeclarationSyntax member)
            return null;

        var declaredParts = member.AncestorsAndSelf()
            .OfType<MemberDeclarationSyntax>()
            .Reverse()
            .Select(GetDeclaredTypeIdentityPart)
            .Where(part => part != null)
            .Cast<string>()
            .ToArray();
        if (declaredParts.Length == 0)
            return null;

        return $"global::{(string.IsNullOrEmpty(namespaceIdentity) ? "" : namespaceIdentity + ".")}" +
               string.Join("+", declaredParts);
    }

    private static string? GetDeclaredTypeIdentityPart(MemberDeclarationSyntax member)
        => member switch
        {
            TypeDeclarationSyntax type =>
                type.Identifier.Text +
                (type.TypeParameterList?.Parameters.Count > 0
                    ? $"`{type.TypeParameterList.Parameters.Count}"
                    : ""),
            EnumDeclarationSyntax @enum => @enum.Identifier.Text,
            DelegateDeclarationSyntax @delegate =>
                @delegate.Identifier.Text +
                (@delegate.TypeParameterList?.Parameters.Count > 0
                    ? $"`{@delegate.TypeParameterList.Parameters.Count}"
                    : ""),
            _ => null
        };

    /// <summary>
    /// Heuristic to determine if an expression looks like an event target.
    /// Event targets are typically member accesses ending with an event-like name
    /// (often capitalized, like Click, Changed, etc.) rather than simple fields.
    /// </summary>
    private static bool LooksLikeEventTarget(ExpressionSyntax expr)
    {
        // Simple heuristic: if it's a member access and the member name looks like an event
        // (PascalCase, often ending in common event suffixes), treat it as an event
        if (expr is MemberAccessExpressionSyntax memberAccess)
        {
            var memberName = memberAccess.Name.Identifier.Text;
            // Common event naming patterns - PascalCase names are often events
            // This is a heuristic; we don't have type information in this phase
            return char.IsUpper(memberName.FirstOrDefault()) &&
                   (memberName.EndsWith("Changed") ||
                    memberName.EndsWith("Click") ||
                    memberName.EndsWith("Event") ||
                    memberName.EndsWith("Handler") ||
                    memberName.EndsWith("Completed") ||
                    memberName.EndsWith("Started") ||
                    memberName.EndsWith("Finished") ||
                    memberName.EndsWith("Raised") ||
                    memberName.EndsWith("Occurred") ||
                    memberName.EndsWith("Triggered") ||
                    memberName.EndsWith("Request") ||
                    memberName.EndsWith("Response") ||
                    memberName.Contains("Event"));
        }

        return false;
    }

    /// <summary>
    /// Converts C# attributes to Calor attributes.
    /// </summary>
    private IReadOnlyList<CalorAttributeNode> ConvertAttributes(SyntaxList<AttributeListSyntax> attributeLists)
    {
        var result = new List<CalorAttributeNode>();

        foreach (var attrList in attributeLists)
        {
            // Extract the attribute target (e.g., "return", "assembly", "field")
            var target = attrList.Target?.Identifier.Text;

            foreach (var attr in attrList.Attributes)
            {
                // Strip C# verbatim identifier @ prefix from attribute names
                // e.g., @My → My, Namespace.@MyOther → Namespace.MyOther
                var name = attr.Name.ToString().Replace("@", "");
                var args = new List<CalorAttributeArgument>();

                if (attr.ArgumentList != null)
                {
                    foreach (var arg in attr.ArgumentList.Arguments)
                    {
                        var argName = arg.NameEquals?.Name.ToString();
                        var value = ConvertAttributeValue(arg.Expression);

                        if (argName != null)
                        {
                            args.Add(new CalorAttributeArgument(argName, value));
                        }
                        else
                        {
                            args.Add(new CalorAttributeArgument(value));
                        }
                    }
                }

                result.Add(new CalorAttributeNode(GetTextSpan(attr), name, args, target));

                // Track COM interop and P/Invoke attribute usage
                if (name is "ComImport" or "Guid" or "InterfaceType" or "CoClass"
                    or "ComVisible" or "ProgId" or "ClassInterface")
                {
                    _context.RecordFeatureUsage("com-interop");
                }
                else if (name is "DllImport" or "MarshalAs" or "StructLayout" or "FieldOffset")
                {
                    _context.RecordFeatureUsage("dllimport");
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Converts an attribute argument expression to an object value.
    /// </summary>
    private object ConvertAttributeValue(ExpressionSyntax expression)
    {
        return expression switch
        {
            LiteralExpressionSyntax literal => literal.Token.Value ?? literal.Token.Text,
            TypeOfExpressionSyntax typeOf => new TypeOfReference(typeOf.Type.ToString()),
            MemberAccessExpressionSyntax memberAccess => new MemberAccessReference(memberAccess.ToString()),
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.BitwiseOrExpression)
                => ConvertBitwiseBinaryExpression(binary, BitwiseOperator.Or),
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.BitwiseAndExpression)
                => ConvertBitwiseBinaryExpression(binary, BitwiseOperator.And),
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.ExclusiveOrExpression)
                => ConvertBitwiseBinaryExpression(binary, BitwiseOperator.Xor),
            PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.BitwiseNotExpression)
                => new BitwiseNotExpression(ConvertAttributeValue(prefix.Operand)),
            ParenthesizedExpressionSyntax paren => ConvertAttributeValue(paren.Expression),
            InvocationExpressionSyntax invocation
                when invocation.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }
                => new NameOfReference(invocation.ArgumentList.Arguments[0].Expression.ToString()),
            _ => expression.ToString()
        };
    }

    private BitwiseBinaryExpression ConvertBitwiseBinaryExpression(BinaryExpressionSyntax binary, BitwiseOperator op)
    {
        var left = ConvertAttributeValue(binary.Left);
        var right = ConvertAttributeValue(binary.Right);
        return new BitwiseBinaryExpression(left, op, right);
    }

    /// <summary>
    /// Extracts the type name from an object creation expression for use as a naming hint.
    /// </summary>
    private static string ExtractTypeHint(ExpressionSyntax expression)
    {
        return expression switch
        {
            ObjectCreationExpressionSyntax objCreation => objCreation.Type.ToString().Split('.').Last().Split('<').First(),
            ImplicitObjectCreationExpressionSyntax => "",
            _ => ""
        };
    }

    /// <summary>
    /// Extracts the target type from a cast expression for use as a naming hint.
    /// </summary>
    private static string ExtractCastTypeHint(ExpressionSyntax expression)
    {
        if (expression is CastExpressionSyntax cast)
            return cast.Type.ToString().Split('.').Last().Split('<').First();
        if (expression is ParenthesizedExpressionSyntax paren && paren.Expression is CastExpressionSyntax innerCast)
            return innerCast.Type.ToString().Split('.').Last().Split('<').First();
        return "";
    }

    /// <summary>
    /// Checks if an expression chain contains an ElementAccessExpressionSyntax (indexer like [0])
    /// at any depth. Used to detect chains like boxes[0].Instance.Property that would
    /// produce [0] in §C{} targets which the parser can't handle.
    /// </summary>
    private static bool ContainsElementAccess(ExpressionSyntax expr)
    {
        var current = expr;
        while (current != null)
        {
            if (current is ElementAccessExpressionSyntax)
                return true;
            if (current is MemberAccessExpressionSyntax ma)
                current = ma.Expression;
            else if (current is InvocationExpressionSyntax inv)
                current = inv.Expression;
            else if (current is ConditionalAccessExpressionSyntax ca)
                current = ca.Expression;
            else
                break;
        }
        return false;
    }

    /// <summary>
    /// Extracts the method name from an invocation expression for use as a naming hint.
    /// </summary>
    private static string ExtractInnerMethodName(InvocationExpressionSyntax invocation)
    {
        if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
            return memberAccess.Name.Identifier.Text;
        if (invocation.Expression is IdentifierNameSyntax identifier)
            return identifier.Identifier.Text;
        return "";
    }
}


/// <summary>
/// Thrown when an expression, pattern, or operator cannot be converted natively
/// and the nearest complete boundary (statement in C#-preserving modes, containing
/// member otherwise) must be preserved verbatim as §CSHARP interop (#770/#774).
/// Caught at member/statement boundaries in ALL conversion modes — unsupported
/// constructs must never degrade into silent substitutions or §ERR poison.
/// </summary>
internal sealed class MemberInteropEscalationException : NotSupportedException
{
    public string FeatureName { get; }
    public int Line { get; }
    public bool PreserveMember { get; }

    public MemberInteropEscalationException(string featureName, int line, string message, bool preserveMember = false)
        : base(message)
    {
        FeatureName = featureName;
        Line = line;
        PreserveMember = preserveMember;
    }
}
