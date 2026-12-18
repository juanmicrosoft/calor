using Calor.Compiler.Ast;
using Calor.Compiler.Binding.BoundTypes;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Binding;

/// <summary>
/// Base class for all bound nodes.
/// </summary>
public abstract class BoundNode
{
    public TextSpan Span { get; }
    public virtual IEnumerable<BoundNode> ChildNodes => Array.Empty<BoundNode>();
    // Only this node's direct write; writes inside children are found by traversal.
    internal virtual BoundExpression? DirectWriteTarget => null;

    protected BoundNode(TextSpan span)
    {
        Span = span;
    }
}

/// <summary>
/// Base class for bound statements.
/// </summary>
public abstract class BoundStatement : BoundNode
{
    protected BoundStatement(TextSpan span) : base(span) { }
}

public abstract class BoundLoopStatement(TextSpan span) : BoundStatement(span)
{
    public IReadOnlyList<BoundExpression> Invariants { get; init; } = [];
}

/// <summary>
/// Base class for bound expressions.
/// </summary>
public abstract class BoundExpression : BoundNode
{
    /// <summary>
    /// v0.14 F-5 — ground-truth <see cref="BoundType"/> representation.
    /// Every BoundExpression provides a non-null <c>Type</c>; string
    /// spellings derive from <see cref="BoundType.DisplayString"/>.
    /// (The <c>string TypeName</c> shim was removed at F-5.)
    /// </summary>
    public abstract BoundType Type { get; }

    // The display type can be OBJECT for recovery without establishing System.Object.
    internal bool HasUnknownInferredType { get; init; }
    internal ArrayBoundType? MethodInputArrayType { get; init; }
    internal GenericInstantiationBoundType? GenericNullabilityType { get; init; }
    internal IReadOnlyList<BoundNamedValue>? AnonymousObjectMembers { get; init; }
    // Effects-only producer identity, independent of nullability and verifier eligibility.
    internal Microsoft.CodeAnalysis.IArrayTypeSymbol? MetadataArrayResultType { get; init; }

    public virtual IReadOnlyList<BoundExpression> Children => Array.Empty<BoundExpression>();
    public virtual IReadOnlyList<BoundExpression> DeferredChildren => Array.Empty<BoundExpression>();
    public override IEnumerable<BoundNode> ChildNodes => Children;

    protected BoundExpression(TextSpan span) : base(span) { }
}

// Computed values never borrow storage identity from their children. Flow retyping
// preserves the direct reference, its selected symbols, and all side-band metadata.
internal interface IBoundStorageExpression
{
    VariableSymbol? ReferencedStorage { get; }
    IReadOnlyList<VariableSymbol> ResolvedStorageCandidates { get; }
    BoundExpression WithFlowType(NominalBoundType type);
}

/// <summary>
/// Bound module containing bound functions.
/// </summary>
public sealed class BoundModule : BoundNode
{
    public string Name { get; }
    public IReadOnlyList<BoundFunction> Functions { get; }
    public IReadOnlyDictionary<SymbolId, Symbol> SymbolsById { get; }
    public override IEnumerable<BoundNode> ChildNodes => Functions;

    public BoundModule(
        TextSpan span,
        string name,
        IReadOnlyList<BoundFunction> functions,
        IReadOnlyDictionary<SymbolId, Symbol>? symbolsById = null)
        : base(span)
    {
        Name = name;
        Functions = functions;
        SymbolsById = symbolsById ?? new Dictionary<SymbolId, Symbol>();
    }
}

/// <summary>
/// Classifies what kind of member a BoundFunction represents.
/// This is a pragmatic trade-off: an 11-variant enum pattern-matched across analysis passes.
/// If it grows beyond ~15 values or needs kind-specific fields, refactor to an ADT.
/// </summary>
public enum BoundMemberKind
{
    TopLevelFunction,
    Method,
    Constructor,
    StaticConstructor,
    PropertyGetter,
    PropertySetter,
    PropertyInit,
    OperatorOverload,
    IndexerGetter,
    IndexerSetter,
    EventAdd,
    EventRemove,
    /// <summary>0.25 F3 (#847): a local function; see <see cref="BoundFunction.EnclosingSymbolId"/>.</summary>
    LocalFunction
}

/// <summary>
/// Bound function with resolved symbols. Also used to represent class members
/// (methods, constructors, property accessors, operators, indexers, events).
/// </summary>
public sealed class BoundFunction : BoundNode
{
    public FunctionSymbol Symbol { get; }
    public SymbolId SymbolId => Symbol.Id;
    public IReadOnlyList<BoundStatement> Body { get; }
    public Scope Scope { get; }
    /// <summary>
    /// Declared effects for this function (e.g., "db:w", "fs:rw").
    /// Used by taint analysis for effect-based sink detection.
    /// </summary>
    public IReadOnlyList<string> DeclaredEffects { get; }

    /// <summary>
    /// What kind of member this bound function represents.
    /// </summary>
    public BoundMemberKind MemberKind { get; }

    /// <summary>
    /// The name of the containing type, or null for top-level functions.
    /// </summary>
    public string? ContainingTypeName { get; }

    /// <summary>
    /// For a <see cref="BoundMemberKind.LocalFunction"/>, the callable whose body
    /// declares it. Analyses keyed by callable charge its body to that callable.
    /// </summary>
    public SymbolId? EnclosingSymbolId { get; init; }
    public IReadOnlyList<BoundExpression> ContractConditions { get; init; } = [];
    public override IEnumerable<BoundNode> ChildNodes => ContractConditions.Cast<BoundNode>().Concat(Body);

    public BoundFunction(TextSpan span, FunctionSymbol symbol, IReadOnlyList<BoundStatement> body, Scope scope)
        : this(span, symbol, body, scope, Array.Empty<string>(), BoundMemberKind.TopLevelFunction, null)
    {
    }

    public BoundFunction(TextSpan span, FunctionSymbol symbol, IReadOnlyList<BoundStatement> body, Scope scope, IReadOnlyList<string> declaredEffects)
        : this(span, symbol, body, scope, declaredEffects, BoundMemberKind.TopLevelFunction, null)
    {
    }

    public BoundFunction(TextSpan span, FunctionSymbol symbol, IReadOnlyList<BoundStatement> body, Scope scope,
        IReadOnlyList<string> declaredEffects, BoundMemberKind memberKind, string? containingTypeName)
        : base(span)
    {
        Symbol = symbol;
        Body = body;
        Scope = scope;
        DeclaredEffects = declaredEffects ?? Array.Empty<string>();
        MemberKind = memberKind;
        ContainingTypeName = containingTypeName;
    }
}

/// <summary>
/// Bound variable declaration.
/// </summary>
public sealed class BoundBindStatement : BoundStatement
{
    public VariableSymbol Variable { get; }
    public SymbolId SymbolId => Variable.Id;
    public BoundExpression? Initializer { get; }
    public override IEnumerable<BoundNode> ChildNodes =>
        Initializer != null ? [Initializer] : Array.Empty<BoundNode>();

    public BoundBindStatement(TextSpan span, VariableSymbol variable, BoundExpression? initializer)
        : base(span)
    {
        Variable = variable;
        Initializer = initializer;
    }
}

/// <summary>
/// Bound variable reference.
/// </summary>
public sealed class BoundVariableExpression : BoundExpression, IBoundStorageExpression
{
    private BoundType _type;
    public VariableSymbol Variable { get; }
    public SymbolId SymbolId => Variable.Id;
    public IReadOnlyList<VariableSymbol> ResolvedSymbols { get; }
    public IReadOnlyList<SymbolId> ResolvedSymbolIds =>
        ResolvedSymbols.Select(symbol => symbol.Id).ToArray();
    public override BoundType Type => _type;
    VariableSymbol IBoundStorageExpression.ReferencedStorage => Variable.StorageIdentity;
    IReadOnlyList<VariableSymbol> IBoundStorageExpression.ResolvedStorageCandidates => ResolvedSymbols;

    BoundExpression IBoundStorageExpression.WithFlowType(NominalBoundType type)
    {
        var copy = (BoundVariableExpression)MemberwiseClone();
        copy._type = type;
        return copy;
    }

    /// <param name="typeOverride">v0.15 E1 slice 2a. When the binder knows the
    /// symbol's type string is not a type it can vouch for — today only the
    /// <c>OBJECT</c> inference fallback on an inferred local used as a call
    /// receiver — it stamps an <see cref="UnresolvedBoundType"/> here instead of
    /// letting the symbol string through as a nominal type. Null (the default)
    /// keeps the historical computation byte-for-byte, so every pre-existing
    /// construction of this node keeps its exact <see cref="BoundType.DisplayString"/>.</param>
    public BoundVariableExpression(
        TextSpan span,
        VariableSymbol variable,
        IReadOnlyList<VariableSymbol>? resolvedSymbols = null,
        BoundType? typeOverride = null)
        : this(span, variable, resolvedSymbols, typeOverride, referenceIdentity: null)
    {
    }

    internal BoundVariableExpression(
        TextSpan span,
        VariableSymbol variable,
        IReadOnlyList<VariableSymbol>? resolvedSymbols,
        BoundType? typeOverride,
        NominalBoundType? referenceIdentity)
        : base(span)
    {
        Variable = variable;
        ResolvedSymbols = resolvedSymbols
            ?? [variable];
        HasUnknownInferredType = ResolvedSymbols.Any(symbol => symbol.StorageIdentity.HasUnknownInferredType);
        if (ResolvedSymbols.Count == 1 && typeOverride is not UnresolvedBoundType)
        {
            MethodInputArrayType = variable.MethodInputArrayType;
            GenericNullabilityType = variable.GenericNullabilityType;
            AnonymousObjectMembers = variable.AnonymousObjectMembers;
            MetadataArrayResultType = variable.StorageIdentity.MetadataArrayResultType;
        }
        if (typeOverride != null)
        {
            // The caller has already decided this reference's type and the
            // symbol's type string is irrelevant — do not canonicalize it.
            // TypeIdentity.Canonicalize throws on an empty/whitespace type
            // string, and a symbol with no recorded type is precisely a case a
            // caller passes an UnresolvedBoundType for.
            _type = typeOverride;
            return;
        }

        string? firstResolvedType = null;
        var singleResolvedType = ResolvedSymbols.Count != 0;
        for (var index = 0; index < ResolvedSymbols.Count; index++)
        {
            var resolvedType = TypeIdentity.Canonicalize(ResolvedSymbols[index].TypeName);
            if (index == 0) firstResolvedType = resolvedType;
            else if (!string.Equals(firstResolvedType, resolvedType, StringComparison.Ordinal))
                singleResolvedType = false;
        }
        var resolvedTypeName = singleResolvedType ? variable.TypeName : "OBJECT";
        // Keep the legacy display projection. Resolved reference identity and
        // annotation are carried separately; ambiguous names do not supply one.
        _type = singleResolvedType
            ? BuildStringAnnotatedTypeOrDefault(variable, resolvedTypeName)
            : new NominalBoundType(resolvedTypeName, NullableAnnotation.Oblivious);
        referenceIdentity ??= ResolvedSymbols.Count == 1 ? variable.InferredReferenceType : null;
        if (singleResolvedType && referenceIdentity is not null && Type is NominalBoundType nominal)
            _type = new NominalBoundType(
                nominal.QualifiedName,
                referenceIdentity.IsKnownReferenceType ? variable.NullableAnnotation : nominal.NullableAnnotation,
                referenceIdentity.Declaration, referenceIdentity.RoslynSymbol);
    }

    // Historical display/annotation projection for constructor compatibility.
    // This spelling-only helper is not a resolved reference-kind classifier.
    private static NominalBoundType BuildStringAnnotatedTypeOrDefault(
        VariableSymbol variable,
        string resolvedTypeName)
    {
        if (IsScalarStringType(resolvedTypeName))
        {
            return new NominalBoundType(resolvedTypeName, variable.NullableAnnotation);
        }

        if (IsNullableStringType(resolvedTypeName)
            && variable.NullableAnnotation == NullableAnnotation.Annotated)
        {
            return new NominalBoundType(resolvedTypeName, NullableAnnotation.Annotated);
        }
        if (IsNullableStringType(resolvedTypeName)
            && variable.NullableAnnotation == NullableAnnotation.NotAnnotated
            && AttributeHelper.TryUnwrapNullableAnnotation(resolvedTypeName, out var referent))
        {
            return new NominalBoundType(referent, NullableAnnotation.NotAnnotated);
        }

        // Preserve the existing decorator-stripped display for nominal names.
        // The checker compares declaration/Roslyn identities, not this spelling.
        var canonical = resolvedTypeName;
        if (canonical.StartsWith('?')) canonical = canonical[1..];
        else if (canonical.EndsWith('?') && canonical.Length > 1) canonical = canonical[..^1];
        if (IsUserReferenceTypeName(canonical))
        {
            return new NominalBoundType(canonical, variable.NullableAnnotation);
        }

        return new NominalBoundType(resolvedTypeName, NullableAnnotation.Oblivious);
    }

    // Legacy display projection only; absence here is not proof of reference kind.
    private static bool IsUserReferenceTypeName(string name) => name switch
    {
        "INT" or "int" or "i32" => false,
        "LONG" or "long" or "i64" => false,
        "SHORT" or "short" or "i16" => false,
        "BYTE" or "byte" or "i8" => false,
        "UINT" or "uint" or "u32" => false,
        "ULONG" or "ulong" or "u64" => false,
        "USHORT" or "ushort" or "u16" => false,
        "UBYTE" or "ubyte" or "u8" => false,
        "FLOAT" or "float" or "f32" => false,
        "DOUBLE" or "double" or "f64" => false,
        "DECIMAL" or "decimal" => false,
        "BOOL" or "bool" => false,
        "CHAR" or "char" => false,
        "VOID" or "void" => false,
        "OBJECT" or "object" => false,  // OBJECT is the multi-resolve sentinel — not a real user type
        "" => false,
        var n when n.Contains('[', StringComparison.Ordinal) => false, // ARRAY[…] / NULLABLE[…]
        _ => true,
    };

    // Kept intentionally in sync with NullabilityChecker.IsScalarString
    // (see src/Calor.Compiler/Binding/NullabilityChecker.cs) and with the
    // canonicalized aliases produced by Binder.TryBuildStringTarget.
    private static bool IsScalarStringType(string typeName) => typeName switch
    {
        "STRING" => true,
        "string" => true,
        "str" => true,
        "System.String" => true,
        _ => false,
    };

    private static bool IsNullableStringType(string typeName) =>
        AttributeHelper.TryUnwrapNullableAnnotation(typeName, out var referent)
        && IsScalarStringType(referent);
}

/// <summary>
/// Bound call statement.
/// </summary>
public sealed class BoundCallStatement : BoundStatement
{
    internal VariableSymbol? CallableStorageIdentity { get; init; }
    internal CallableMutationSummary ObservedCallableEffects { get; init; } = CallableMutationSummary.Empty;
    public string Target { get; }
    public IReadOnlyList<BoundExpression> Arguments { get; }
    public FunctionSymbol? ResolvedSymbol { get; }
    public SymbolId? ResolvedSymbolId => ResolvedSymbol?.Id;
    public IReadOnlyList<FunctionSymbol> ResolvedSymbols { get; }
    public VariableSymbol? ReceiverSymbol { get; }
    public SymbolId? ReceiverSymbolId => ReceiverSymbol?.Id;
    public TypeSymbol? ReceiverTypeSymbol { get; }
    public SymbolId? ReceiverTypeSymbolId => ReceiverTypeSymbol?.Id;
    /// <inheritdoc cref="BoundCallExpression.Receiver"/>
    public BoundExpression? Receiver { get; }
    public TextSpan CalleeSpan { get; }
    public TextSpan? ReceiverSpan { get; }
    public bool IsInaccessibleCall { get; }
    // Preserved overloads veto native-name and metadata fallback, not emission.
    internal bool HasOpaqueOverloads { get; init; }
    internal bool HasUnresolvedArguments { get; init; }
    public IReadOnlyList<string?>? ArgumentNames { get; }
    public IReadOnlyList<string?>? ArgumentModifiers { get; }
    public IReadOnlyList<string>? TypeArguments { get; }
    /// <summary>Fully-qualified receiver type retained for exact external-call analyses.</summary>
    public string? ResolvedTypeName { get; }
    /// <summary>Method name retained for exact external-call analyses.</summary>
    public string? ResolvedMethodName { get; }
    /// <summary>Resolved parameter types retained for overload-sensitive analyses.</summary>
    public IReadOnlyList<string>? ResolvedParameterTypes { get; }
    /// <summary>Selected metadata formal index for each source-order argument; -1 is unmapped.</summary>
    public IReadOnlyList<int>? ArgumentParameterIndices { get; init; }
    /// <summary>Actual native selections, including each conditional alternative's own argument map.</summary>
    public IReadOnlyList<ResolvedOverloadMatch> SelectedOverloadMatches { get; init; } = [];
    public override IEnumerable<BoundNode> ChildNodes =>
        CallableStorageIdentity?.EventDeclaration is not null && Receiver is not null
            ? [Receiver, .. Arguments] : Arguments;

    public BoundCallStatement(
        TextSpan span,
        string target,
        IReadOnlyList<BoundExpression> arguments,
        FunctionSymbol? resolvedSymbol = null,
        IReadOnlyList<string?>? argumentNames = null,
        IReadOnlyList<string?>? argumentModifiers = null,
        VariableSymbol? receiverSymbol = null,
        IReadOnlyList<FunctionSymbol>? resolvedSymbols = null,
        TextSpan? calleeSpan = null,
        TextSpan? receiverSpan = null,
        bool isInaccessibleCall = false,
        IReadOnlyList<string>? typeArguments = null,
        TypeSymbol? receiverTypeSymbol = null,
        string? resolvedTypeName = null,
        string? resolvedMethodName = null,
        IReadOnlyList<string>? resolvedParameterTypes = null,
        BoundExpression? receiver = null)
        : base(span)
    {
        Target = target;
        Arguments = arguments;
        ResolvedSymbol = resolvedSymbol;
        ResolvedSymbols = resolvedSymbols
            ?? (resolvedSymbol == null ? Array.Empty<FunctionSymbol>() : [resolvedSymbol]);
        ArgumentNames = argumentNames;
        ArgumentModifiers = argumentModifiers;
        TypeArguments = typeArguments;
        ReceiverSymbol = receiverSymbol;
        ReceiverTypeSymbol = receiverTypeSymbol;
        Receiver = receiver;
        CalleeSpan = calleeSpan ?? span;
        ReceiverSpan = receiverSpan;
        IsInaccessibleCall = isInaccessibleCall;
        ResolvedTypeName = resolvedTypeName;
        ResolvedMethodName = resolvedMethodName;
        ResolvedParameterTypes = resolvedParameterTypes;
    }
}

/// <summary>
/// Bound return statement.
/// </summary>
public sealed class BoundReturnStatement : BoundStatement
{
    public BoundExpression? Expression { get; }
    public override IEnumerable<BoundNode> ChildNodes =>
        Expression != null ? [Expression] : Array.Empty<BoundNode>();

    public BoundReturnStatement(TextSpan span, BoundExpression? expression)
        : base(span)
    {
        Expression = expression;
    }
}

/// <summary>
/// Bound for loop.
/// </summary>
public sealed class BoundForStatement : BoundLoopStatement
{
    public VariableSymbol LoopVariable { get; }
    public BoundExpression From { get; }
    public BoundExpression To { get; }
    public BoundExpression? Step { get; }
    public BoundExpression? Condition { get; }
    public BoundStatement? Update { get; }
    public IReadOnlyList<BoundStatement> Body { get; }
    public override IEnumerable<BoundNode> ChildNodes
    {
        get
        {
            yield return From;
            foreach (var invariant in Invariants)
                yield return invariant;
            if (Condition != null)
            {
                yield return Condition;
                if (Update != null)
                    yield return Update;
            }
            else
            {
                yield return To;
                if (Step != null)
                    yield return Step;
            }
            foreach (var statement in Body)
                yield return statement;
        }
    }

    public BoundForStatement(
        TextSpan span,
        VariableSymbol loopVariable,
        BoundExpression from,
        BoundExpression to,
        BoundExpression? step,
        IReadOnlyList<BoundStatement> body,
        BoundExpression? condition = null,
        BoundStatement? update = null)
        : base(span)
    {
        LoopVariable = loopVariable;
        From = from;
        To = to;
        Step = step;
        Body = body;
        Condition = condition;
        Update = update;
    }
}

/// <summary>
/// Bound while loop.
/// </summary>
public sealed class BoundWhileStatement : BoundLoopStatement
{
    public BoundExpression Condition { get; }
    public IReadOnlyList<BoundStatement> Body { get; }
    public override IEnumerable<BoundNode> ChildNodes => [.. Invariants, Condition, .. Body];

    public BoundWhileStatement(TextSpan span, BoundExpression condition, IReadOnlyList<BoundStatement> body)
        : base(span)
    {
        Condition = condition;
        Body = body;
    }
}

/// <summary>
/// Bound if statement.
/// </summary>
public sealed class BoundIfStatement : BoundStatement
{
    public BoundExpression Condition { get; }
    public IReadOnlyList<BoundStatement> ThenBody { get; }
    public IReadOnlyList<BoundElseIfClause> ElseIfClauses { get; }
    public IReadOnlyList<BoundStatement>? ElseBody { get; }
    public override IEnumerable<BoundNode> ChildNodes
    {
        get
        {
            yield return Condition;
            foreach (var statement in ThenBody)
                yield return statement;
            foreach (var clause in ElseIfClauses)
                yield return clause;
            if (ElseBody != null)
            {
                foreach (var statement in ElseBody)
                    yield return statement;
            }
        }
    }

    public BoundIfStatement(
        TextSpan span,
        BoundExpression condition,
        IReadOnlyList<BoundStatement> thenBody,
        IReadOnlyList<BoundElseIfClause> elseIfClauses,
        IReadOnlyList<BoundStatement>? elseBody)
        : base(span)
    {
        Condition = condition;
        ThenBody = thenBody;
        ElseIfClauses = elseIfClauses;
        ElseBody = elseBody;
    }
}

/// <summary>
/// Bound else-if clause.
/// </summary>
public sealed class BoundElseIfClause : BoundNode
{
    public BoundExpression Condition { get; }
    public IReadOnlyList<BoundStatement> Body { get; }
    public override IEnumerable<BoundNode> ChildNodes => [Condition, .. Body];

    public BoundElseIfClause(TextSpan span, BoundExpression condition, IReadOnlyList<BoundStatement> body)
        : base(span)
    {
        Condition = condition;
        Body = body;
    }
}

/// <summary>
/// Bound binary operation.
/// </summary>
public sealed class BoundBinaryExpression : BoundExpression
{
    internal IReadOnlySet<string> InvalidatedLeftNarrowingNames { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);
    public BinaryOperator Operator { get; }
    public BoundExpression Left { get; }
    public BoundExpression Right { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children { get; }

    public BoundBinaryExpression(
        TextSpan span,
        BinaryOperator op,
        BoundExpression left,
        BoundExpression right,
        string resultType)
        : base(span)
    {
        Operator = op;
        Left = left;
        Right = right;
        // v0.14 nullability: string concatenation is provably non-null per
        // .NET spec (String.Concat substitutes "" for null operands).
        // Without this, §B{joined:string} (+ a b) trips Calor0272 falsely
        // for the same D3-Oblivious reason as string literals.
        Type = new NominalBoundType(
            resultType,
            resultType == "STRING"
                ? NullableAnnotation.NotAnnotated
                : NullableAnnotation.Oblivious);
        Children = [left, right];
    }
}

/// <summary>
/// Bound integer literal.
/// </summary>
public sealed class BoundIntLiteral : BoundExpression
{
    public long Value { get; }
    public ulong UnsignedValue { get; }
    public bool IsUnsigned { get; }
    public override BoundType Type { get; }

    public BoundIntLiteral(TextSpan span, long value)
        : this(
            span,
            value,
            unchecked((ulong)value),
            isUnsigned: false,
            value is > int.MaxValue or < int.MinValue ? "LONG" : "INT")
    {
    }

    public BoundIntLiteral(
        TextSpan span,
        long value,
        ulong unsignedValue,
        bool isUnsigned,
        string typeName)
        : base(span)
    {
        Value = value;
        UnsignedValue = unsignedValue;
        IsUnsigned = isUnsigned;
        Type = new NominalBoundType(typeName ?? throw new ArgumentNullException(nameof(typeName)));
    }
}

/// <summary>
/// Bound string literal.
/// </summary>
public sealed class BoundStringLiteral : BoundExpression
{
    public string Value { get; }
    public bool IsMultiline { get; }
    public bool IsUtf8 { get; }
    public override BoundType Type { get; }

    public BoundStringLiteral(TextSpan span, string value)
        : this(span, value, isMultiline: false, isUtf8: false)
    {
    }

    public BoundStringLiteral(
        TextSpan span,
        string value,
        bool isMultiline,
        bool isUtf8,
        Microsoft.CodeAnalysis.INamedTypeSymbol? stringType = null)
        : base(span)
    {
        Value = value ?? throw new ArgumentNullException(nameof(value));
        IsMultiline = isMultiline;
        IsUtf8 = isUtf8;
        // v0.14 nullability slice 1 of N: Calor-native string literals
        // (and BoundStringLiteral-shaped emissions like nameof) are provably
        // non-null. Without NotAnnotated the default Oblivious annotation
        // causes §B{x:string} STR:"hi" to trip Calor0272 (D3: Oblivious is
        // treated as possibly-null). BoundBinaryExpression string
        // concatenation is fixed alongside; BoundStructuralExpression STRING
        // results (Substring, Trim, StringBuilder.ToString, ...) and
        // BoundConditionalExpression STRING results are still Oblivious and
        // tracked separately as follow-up. ReadOnlySpan<byte> literals are
        // equally non-null.
        Type = new NominalBoundType(
            isUtf8 ? "ReadOnlySpan<BYTE>" : "STRING",
            NullableAnnotation.NotAnnotated,
            roslynSymbol: isUtf8 ? null : stringType);
    }
}

/// <summary>
/// Bound boolean literal.
/// </summary>
public sealed class BoundBoolLiteral : BoundExpression
{
    public bool Value { get; }
    public override BoundType Type { get; } = new NominalBoundType("BOOL");

    public BoundBoolLiteral(TextSpan span, bool value)
        : base(span)
    {
        Value = value;
    }
}

/// <summary>
/// Bound float literal.
/// </summary>
public sealed class BoundFloatLiteral : BoundExpression
{
    public double Value { get; }
    public override BoundType Type { get; }

    public BoundFloatLiteral(TextSpan span, double value)
        : this(span, value, "FLOAT")
    {
    }

    public BoundFloatLiteral(TextSpan span, double value, string typeName)
        : base(span)
    {
        Value = value;
        Type = new NominalBoundType(typeName ?? throw new ArgumentNullException(nameof(typeName)));
    }
}

/// <summary>
/// Bound decimal literal. The decimal payload is retained exactly and is never
/// round-tripped through double.
/// </summary>
public sealed class BoundDecimalLiteral : BoundExpression
{
    public decimal Value { get; }
    public override BoundType Type { get; } = new NominalBoundType("DECIMAL");

    public BoundDecimalLiteral(TextSpan span, decimal value)
        : base(span)
    {
        Value = value;
    }
}

/// <summary>
/// Bound C# null literal. Its nominal type is intentionally not STRING; receiving
/// boundaries decide whether null is applicable to their declared reference type.
/// </summary>
public sealed class BoundNullLiteral : BoundExpression
{
    public override BoundType Type { get; } =
        new NominalBoundType("NULL", NullableAnnotation.Annotated);

    public BoundNullLiteral(TextSpan span) : base(span)
    {
    }
}

/// <summary>
/// Bound unary operation.
/// </summary>
public sealed class BoundUnaryExpression : BoundExpression
{
    public Ast.UnaryOperator Operator { get; }
    public BoundExpression Operand { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children { get; }
    internal override BoundExpression? DirectWriteTarget =>
        Operator is UnaryOperator.PreIncrement or UnaryOperator.PostIncrement
            or UnaryOperator.PreDecrement or UnaryOperator.PostDecrement ? Operand : null;

    public BoundUnaryExpression(TextSpan span, Ast.UnaryOperator op, BoundExpression operand, string resultType)
        : base(span)
    {
        Operator = op;
        Operand = operand;
        Type = new NominalBoundType(resultType);
        Children = [operand];
    }
}

/// <summary>
/// Bound call expression.
/// </summary>
public class BoundCallExpression : BoundExpression
{
    internal Microsoft.CodeAnalysis.IMethodSymbol? ResolvedMetadataMethod { get; init; }
    // The actual receiver used for metadata overload selection, before any boxing.
    internal Microsoft.CodeAnalysis.ITypeSymbol? ResolvedMetadataReceiverType { get; init; }
    internal Microsoft.CodeAnalysis.IMethodSymbol? CollectionMethodDefinition { get; init; }
    internal bool MutatesOnlyFreshCollectionReceiver { get; init; }
    internal VariableSymbol? CallableStorageIdentity { get; init; }
    internal CallableMutationSummary ObservedCallableEffects { get; init; } = CallableMutationSummary.Empty;
    public string Target { get; }
    public IReadOnlyList<BoundExpression> Arguments { get; }
    public FunctionSymbol? ResolvedSymbol { get; }
    public SymbolId? ResolvedSymbolId => ResolvedSymbol?.Id;
    public IReadOnlyList<FunctionSymbol> ResolvedSymbols { get; }
    public VariableSymbol? ReceiverSymbol { get; }
    public SymbolId? ReceiverSymbolId => ReceiverSymbol?.Id;
    public TypeSymbol? ReceiverTypeSymbol { get; }
    public SymbolId? ReceiverTypeSymbolId => ReceiverTypeSymbol?.Id;

    /// <summary>
    /// v0.15 E1 slice 2a — the bound receiver of a dotted call, as a real
    /// <see cref="BoundExpression"/> carrying a real <see cref="BoundType"/>.
    /// Four shapes, and no fifth:
    /// <list type="bullet">
    /// <item><c>x.M</c>, <c>x</c> a bound local/parameter/field →
    /// <see cref="BoundVariableExpression"/>. Its <c>Type</c> is the symbol's,
    /// except that the binder's <c>OBJECT</c> inference fallback on an inferred
    /// local becomes <see cref="UnresolvedBoundType"/>.</item>
    /// <item><c>a.b.M</c> → a <see cref="BoundFieldAccessExpression"/> chain over
    /// the bound head, typed <see cref="UnresolvedBoundType"/> because the binder
    /// does not type members of the head today.</item>
    /// <item><c>System.Console.M</c>, <c>OrderRepo.M</c> →
    /// <see cref="BoundTypeReferenceExpression"/>.</item>
    /// <item>anything else — a bare call, or a dotted head that is neither bound
    /// nor written as a type reference (<c>foo.Bar</c>, <c>this.sb.Append</c>) →
    /// <c>null</c>. Null means "the binder has nothing to say", never
    /// "no receiver exists".</item>
    /// </list>
    ///
    /// <para>Deliberately NOT part of <see cref="Children"/>/<c>ChildNodes</c>:
    /// it is a side-band view of the receiver, like <see cref="ReceiverSymbol"/>
    /// and <see cref="ReceiverSpan"/> already are. Putting it in the child
    /// enumeration would change every existing bound-tree walk (dataflow, taint,
    /// nullability, the effect collector's own <c>Descendants</c>), which this
    /// slice does not do.</para>
    /// </summary>
    public BoundExpression? Receiver { get; }
    public TextSpan CalleeSpan { get; }
    public TextSpan? ReceiverSpan { get; }
    public bool IsInaccessibleCall { get; }
    internal bool HasOpaqueOverloads { get; init; }
    internal bool HasUnresolvedArguments { get; init; }
    public override BoundType Type { get; }
    public BoundExpression? EvaluatedReceiver { get; init; }
    internal Microsoft.CodeAnalysis.IMethodSymbol? SelectedSourceMethod { get; init; }
    internal ClassDefinitionNode? SourceStaticMethodOwner { get; init; }
    // A reduced source extension is represented as its selected static call:
    // Arguments[0] is the receiver, already included in the child enumeration.
    internal bool IsSourceExtensionCall { get; init; }
    public override IReadOnlyList<BoundExpression> Children =>
        !IsSourceExtensionCall && EvaluatedReceiver is { } receiver ? [receiver, .. Arguments] : Arguments;

    /// <summary>
    /// Named argument labels, argument modifiers, and explicit generic arguments
    /// are retained so a later overload/SymbolId pass can resolve the exact call.
    /// </summary>
    public IReadOnlyList<string?>? ArgumentNames { get; }
    public IReadOnlyList<string?>? ArgumentModifiers { get; }
    public IReadOnlyList<string>? TypeArguments { get; }

    /// <summary>
    /// Fully-qualified type name resolved during binding (e.g., "System.Console").
    /// Null if the type could not be resolved.
    /// </summary>
    public string? ResolvedTypeName { get; }

    /// <summary>
    /// Method name resolved during binding (e.g., "WriteLine").
    /// Null if the method could not be resolved.
    /// </summary>
    public string? ResolvedMethodName { get; }

    /// <summary>
    /// Parameter types resolved during binding (e.g., ["System.String"]).
    /// Null if parameter types could not be resolved.
    /// </summary>
    public IReadOnlyList<string>? ResolvedParameterTypes { get; }
    /// <inheritdoc cref="BoundCallStatement.ArgumentParameterIndices"/>
    public IReadOnlyList<int>? ArgumentParameterIndices { get; init; }
    /// <inheritdoc cref="BoundCallStatement.SelectedOverloadMatches"/>
    public IReadOnlyList<ResolvedOverloadMatch> SelectedOverloadMatches { get; init; } = [];

    public BoundCallExpression(
        TextSpan span,
        string target,
        IReadOnlyList<BoundExpression> arguments,
        string resultType,
        string? resolvedTypeName = null,
        string? resolvedMethodName = null,
        IReadOnlyList<string>? resolvedParameterTypes = null,
        IReadOnlyList<string?>? argumentNames = null,
        IReadOnlyList<string?>? argumentModifiers = null,
        IReadOnlyList<string>? typeArguments = null,
        FunctionSymbol? resolvedSymbol = null,
        VariableSymbol? receiverSymbol = null,
        IReadOnlyList<FunctionSymbol>? resolvedSymbols = null,
        TextSpan? calleeSpan = null,
        TextSpan? receiverSpan = null,
        bool isInaccessibleCall = false,
        TypeSymbol? receiverTypeSymbol = null,
        BoundType? annotatedReturnType = null,
        BoundExpression? receiver = null)
        : base(span)
    {
        Target = target;
        Arguments = arguments;
        ResolvedSymbol = resolvedSymbol;
        ResolvedSymbols = resolvedSymbols
            ?? (resolvedSymbol == null ? Array.Empty<FunctionSymbol>() : [resolvedSymbol]);
        // v0.14 §S3b (nullability workstream): when MetadataBinder resolved a
        // BCL-shaped call, it hands back an annotated BoundType. Prefer that
        // over the plain resultType-string wrap so downstream consumers
        // (Calor0272 emitter, §S6 array-element checks, S8's typed CFG
        // null-state slice) see real nullability annotations instead of the
        // always-Oblivious default. §S6 broadens the accepted shape from
        // NominalBoundType to BoundType so IArrayTypeSymbol returns surface
        // as element-annotation-preserving ArrayBoundType.
        Type = annotatedReturnType ?? new NominalBoundType(resultType);
        ResolvedTypeName = resolvedTypeName;
        ResolvedMethodName = resolvedMethodName;
        ResolvedParameterTypes = resolvedParameterTypes;
        ArgumentNames = argumentNames;
        ArgumentModifiers = argumentModifiers;
        TypeArguments = typeArguments;
        ReceiverSymbol = receiverSymbol;
        ReceiverTypeSymbol = receiverTypeSymbol;
        Receiver = receiver;
        CalleeSpan = calleeSpan ?? span;
        ReceiverSpan = receiverSpan;
        IsInaccessibleCall = isInaccessibleCall;
    }
}

/// <summary>
/// #762 B1: an accepted expression the binder cannot yet bind structurally. Subclasses
/// BoundCallExpression with the historical zero-child "&lt;unsupported:TypeName&gt;" shape so
/// every existing checker's pattern-match and traversal behavior is BIT-IDENTICAL to the
/// old fallback (the B1 "zero checker behavior change" exit criterion, by construction) —
/// the node stays an opaque non-constant value (the div-by-zero lesson). What B1 adds is
/// the type itself (so later phases can attach children and deferred-evaluation marking
/// without another checker-visible shape change) and the Calor0259 diagnostic that carries
/// the incomplete-fraction instrument. Children arrive per family PR; Tier-B residuals get
/// explicit extractors in B8 (scoping doc D2).
/// </summary>
public sealed class BoundIncompleteExpression : BoundCallExpression
{
    /// <summary>The concrete ExpressionNode class that lacked a binder.</summary>
    public string NodeTypeName { get; }

    /// <summary>Why this class is incomplete (F-1 tier reason or "family PR pending").</summary>
    public string Reason { get; }

    /// <summary>#762 B8 (D2 Tier-B extractors): bound children of a residual class,
    /// retained instead of erased. Deliberately NOT in Arguments — the node's
    /// checker-visible BoundCallExpression shape stays zero-arg opaque; traversals see
    /// these via BoundChildren.Of, deferred-marked via DeferredOf (the analysis story
    /// for the wrapping construct is still out of scope).</summary>
    public IReadOnlyList<BoundExpression> RetainedChildren { get; }
    public override IReadOnlyList<BoundExpression> Children => RetainedChildren;
    public override IReadOnlyList<BoundExpression> DeferredChildren => RetainedChildren;

    public BoundIncompleteExpression(TextSpan span, string nodeTypeName, string reason,
        IReadOnlyList<BoundExpression>? retainedChildren = null)
        : base(span, $"<unsupported:{nodeTypeName}>", Array.Empty<BoundExpression>(), "OBJECT")
    {
        NodeTypeName = nodeTypeName;
        Reason = reason;
        RetainedChildren = retainedChildren ?? Array.Empty<BoundExpression>();
    }
}

/// <summary>#762 B8 (item-8 disposition): a generic-type reference in expression
/// position (legacy §G / inline generic syntax), promoted to Tier A. TypeName is the
/// composed parser-surface form ("List&lt;i32&gt;" — the two-layer vocabulary's second
/// layer, no-space commas per the B5 decision record). No expression children.</summary>
public sealed class BoundGenericTypeExpression : BoundExpression
{
    public string GenericTypeName { get; }
    public IReadOnlyList<string> TypeArguments { get; }
    public override BoundType Type { get; }
    public BoundGenericTypeExpression(TextSpan span, string genericTypeName,
        IReadOnlyList<string> typeArguments) : base(span)
    {
        GenericTypeName = genericTypeName;
        TypeArguments = typeArguments;
        Type = new NominalBoundType(typeArguments.Count == 0
            ? genericTypeName
            : $"{genericTypeName}<{string.Join(",", typeArguments)}>");
    }
}

/// <summary>A bound name→value pair (anonymous-object, record, and with-expression members).
/// Carries the assignment's own span so checkers can point at the field, not just its value.</summary>
public sealed record BoundNamedValue(string Name, BoundExpression Value, TextSpan Span);

/// <summary>
/// Compatibility entry point for B-series analyses. Child enumeration is owned by each
/// node's universal <see cref="BoundExpression.Children"/> contract.
/// </summary>
public static class BoundChildren
{
    public static IEnumerable<BoundExpression> Of(BoundExpression expression) =>
        expression.Children;

    public static IEnumerable<BoundExpression> DeferredOf(BoundExpression expression) =>
        expression.DeferredChildren;
}

/// <summary>#762 B2: invocation of a function VALUE (computed target). Return type is
/// unknowable without function types (0.14); "OBJECT" is the explicit placeholder.</summary>
public sealed class BoundExpressionCall : BoundExpression
{
    public BoundExpression Target { get; }
    public IReadOnlyList<BoundExpression> Arguments { get; }
    public IReadOnlyList<string?>? ArgumentNames { get; }
    public IReadOnlyList<string?>? ArgumentModifiers { get; }
    public IReadOnlyList<string>? TypeArguments { get; }
    internal CallableMutationSummary ObservedCallableEffects { get; init; } = CallableMutationSummary.Empty;
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children => [Target, .. Arguments];

    public BoundExpressionCall(TextSpan span, BoundExpression target,
        IReadOnlyList<BoundExpression> arguments, BoundType? resultType = null,
        IReadOnlyList<string?>? argumentNames = null, IReadOnlyList<string?>? argumentModifiers = null,
        IReadOnlyList<string>? typeArguments = null) : base(span)
    {
        Target = target;
        Arguments = arguments;
        ArgumentNames = argumentNames;
        ArgumentModifiers = argumentModifiers;
        TypeArguments = typeArguments;
        Type = resultType ?? new NominalBoundType("OBJECT");
    }
}

/// <summary>#762 B2: anonymous object creation — member values are bound children.</summary>
public sealed class BoundAnonymousObjectCreation : BoundExpression
{
    public IReadOnlyList<BoundNamedValue> Initializers { get; }
    public override BoundType Type { get; } = new NominalBoundType("OBJECT");
    public override IReadOnlyList<BoundExpression> Children =>
        Initializers.Select(initializer => initializer.Value).ToArray();

    public BoundAnonymousObjectCreation(TextSpan span, IReadOnlyList<BoundNamedValue> initializers)
        : base(span)
    {
        Initializers = initializers;
        AnonymousObjectMembers = initializers;
    }
}

/// <summary>#762 B2: record creation — typed by the record name; field values bound.</summary>
public sealed class BoundRecordCreation : BoundExpression
{
    public IReadOnlyList<BoundNamedValue> Fields { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children =>
        Fields.Select(item => item.Value).ToArray();

    public BoundRecordCreation(TextSpan span, string typeName, IReadOnlyList<BoundNamedValue> fields)
        : base(span)
    {
        Type = new NominalBoundType(typeName);
        Fields = fields;
    }
}

/// <summary>#762 B2: with-expression — same type as its target; assignments bound.</summary>
public sealed class BoundWithExpression : BoundExpression
{
    public BoundExpression Target { get; }
    public IReadOnlyList<BoundNamedValue> Assignments { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children =>
        [Target, .. Assignments.Select(assignment => assignment.Value)];

    public BoundWithExpression(TextSpan span, BoundExpression target,
        IReadOnlyList<BoundNamedValue> assignments) : base(span)
    {
        Target = target;
        Assignments = assignments;
        Type = new NominalBoundType(target.Type.DisplayString);
    }
}

/// <summary>#762 B2: throw-expression — never produces a value; "NEVER" is the explicit type.</summary>
public sealed class BoundThrowExpression : BoundExpression
{
    public BoundExpression Exception { get; }
    public override BoundType Type { get; } = new NominalBoundType("NEVER", NullableAnnotation.NotAnnotated);
    public override IReadOnlyList<BoundExpression> Children => [Exception];

    public BoundThrowExpression(TextSpan span, BoundExpression exception) : base(span)
        => Exception = exception;
}

/// <summary>A bound key→value expression pair (dictionary entries).</summary>
public sealed record BoundPair(BoundExpression Key, BoundExpression Value, TextSpan Span);

/// <summary>#762 B3: array creation — size and initializers are bound children.</summary>
public sealed class BoundArrayCreation : BoundExpression
{
    public string Id { get; }
    public string Name { get; }
    public string ElementType { get; }
    public BoundExpression? Size { get; }
    public IReadOnlyList<BoundExpression> Initializer { get; }
    public AttributeCollection Attributes { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children =>
        Size == null ? Initializer : [Size, .. Initializer];

    public BoundArrayCreation(TextSpan span, string id, string name, string elementType,
        BoundExpression? size, IReadOnlyList<BoundExpression> initializer,
        AttributeCollection? attributes = null, ArrayBoundType? arrayType = null) : base(span)
    {
        Id = id; Name = name; ElementType = elementType; Size = size; Initializer = initializer;
        Attributes = attributes ?? new AttributeCollection();
        MethodInputArrayType = arrayType;
        Type = new NominalBoundType($"{elementType}[]", NullableAnnotation.NotAnnotated);
    }
}

/// <summary>#762 B3: indexed element access. Unavailable element inference
/// retains OBJECT only as a non-authoritative recovery type.</summary>
public sealed class BoundArrayAccess : BoundExpression
{
    public BoundExpression Array { get; }
    public BoundExpression Index { get; }

    /// <summary>
    /// 0.30: the metadata indexer Roslyn selects for this access when the receiver is a
    /// metadata type other than an array (<c>config["k"]</c> → <c>IConfiguration.this[string]</c>).
    /// Null for arrays, source types and receivers that do not resolve. The effect pass
    /// charges the selected accessor's contract, or <c>unknown</c> without one.
    /// </summary>
    internal Microsoft.CodeAnalysis.IPropertySymbol? ResolvedIndexer { get; init; }

    /// <summary>The receiver type the indexer was selected on (see <see cref="ResolvedIndexer"/>).</summary>
    internal Microsoft.CodeAnalysis.ITypeSymbol? ResolvedIndexerReceiver { get; init; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children => [Array, Index];

    public BoundArrayAccess(TextSpan span, BoundExpression array, BoundExpression index,
        string? elementTypeName = null, BoundType? resolvedType = null) : base(span)
    {
        Array = array; Index = index;
        resolvedType ??= index is not BoundRangeExpression && !array.HasUnknownInferredType
            && NullabilityChecker.GetMethodInputArrayType(array) is { Rank: 1 } typedArray
                ? typedArray.ElementType : null;
        var arrayTypeName = array.Type.DisplayString;
        elementTypeName ??= arrayTypeName.EndsWith("[]", StringComparison.Ordinal)
            ? arrayTypeName[..^2]
            : null;
        Type = resolvedType is not null and not UnresolvedBoundType
            ? resolvedType : new NominalBoundType(elementTypeName ?? "OBJECT");
        MethodInputArrayType = Type as ArrayBoundType;
        GenericNullabilityType = Type as GenericInstantiationBoundType;
        HasUnknownInferredType = array.HasUnknownInferredType || resolvedType is null or UnresolvedBoundType;
    }
}

/// <summary>#762 B3: array length — always INT.</summary>
public sealed class BoundArrayLength : BoundExpression
{
    public BoundExpression Array { get; }
    public override BoundType Type { get; } = new NominalBoundType("INT");
    public override IReadOnlyList<BoundExpression> Children => [Array];

    public BoundArrayLength(TextSpan span, BoundExpression array) : base(span) => Array = array;
}

/// <summary>#762 B3: multi-dimensional array creation.</summary>
public sealed class BoundMultiDimArrayCreation : BoundExpression
{
    public string Id { get; }
    public string Name { get; }
    public string ElementType { get; }
    public int Rank { get; }
    public IReadOnlyList<BoundExpression> DimensionSizes { get; }
    /// <summary>Row structure RETAINED (B3 review M2): rectangularity/shape-vs-rank
    /// validation needs it; flattening happens only in BoundChildren.Of.</summary>
    public IReadOnlyList<IReadOnlyList<BoundExpression>> InitializerRows { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children =>
        [.. DimensionSizes, .. InitializerRows.SelectMany(row => row)];

    public BoundMultiDimArrayCreation(TextSpan span, string id, string name, string elementType,
        int rank, IReadOnlyList<BoundExpression> dimensionSizes,
        IReadOnlyList<IReadOnlyList<BoundExpression>> initializerRows, ArrayBoundType? arrayType = null)
        : base(span)
    {
        Id = id; Name = name; ElementType = elementType; Rank = rank;
        DimensionSizes = dimensionSizes; InitializerRows = initializerRows;
        MethodInputArrayType = arrayType;
        Type = new NominalBoundType(
            $"{elementType}[{new string(',', Math.Max(0, rank - 1))}]", NullableAnnotation.NotAnnotated);
    }
}

/// <summary>#762 B3: multi-dimensional array access.</summary>
public sealed class BoundMultiDimArrayAccess : BoundExpression
{
    public BoundExpression Array { get; }
    public IReadOnlyList<BoundExpression> Indices { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children => [Array, .. Indices];

    public BoundMultiDimArrayAccess(TextSpan span, BoundExpression array,
        IReadOnlyList<BoundExpression> indices) : base(span)
    {
        Array = array; Indices = indices;
        var resolvedType = !array.HasUnknownInferredType
            && NullabilityChecker.GetMethodInputArrayType(array) is { } typedArray
            && typedArray.Rank == indices.Count ? typedArray.ElementType : null;
        // Display-only recovery must not establish an element identity.
        var t = array.Type.DisplayString;
        var open = t.LastIndexOf('[');
        Type = resolvedType is not null and not UnresolvedBoundType
            ? resolvedType : new NominalBoundType(open > 0 ? t[..open] : "OBJECT");
        MethodInputArrayType = Type as ArrayBoundType;
        GenericNullabilityType = Type as GenericInstantiationBoundType;
        HasUnknownInferredType = array.HasUnknownInferredType || resolvedType is null or UnresolvedBoundType;
    }
}

/// <summary>#762 B3: index-from-end (^n).</summary>
public sealed class BoundIndexFromEnd : BoundExpression
{
    public BoundExpression Offset { get; }
    public override BoundType Type { get; } = new NominalBoundType("INDEX");
    public override IReadOnlyList<BoundExpression> Children => [Offset];

    public BoundIndexFromEnd(TextSpan span, BoundExpression offset) : base(span) => Offset = offset;
}

/// <summary>#762 B3: range (a..b) — either bound may be absent.</summary>
public sealed class BoundRangeExpression : BoundExpression
{
    public BoundExpression? Start { get; }
    public BoundExpression? End { get; }
    public override BoundType Type { get; } = new NominalBoundType("RANGE");
    public override IReadOnlyList<BoundExpression> Children =>
        new[] { Start, End }.Where(expression => expression != null).Cast<BoundExpression>().ToArray();

    public BoundRangeExpression(TextSpan span, BoundExpression? start, BoundExpression? end)
        : base(span)
    { Start = start; End = end; }
}

/// <summary>#762 B3: list creation.</summary>
public sealed class BoundListCreation : BoundExpression
{
    public string Id { get; }
    public string Name { get; }
    public string ElementType { get; }
    public IReadOnlyList<BoundExpression> Elements { get; }
    public AttributeCollection Attributes { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children => Elements;

    public BoundListCreation(TextSpan span, string id, string name, string elementType,
        IReadOnlyList<BoundExpression> elements, AttributeCollection? attributes = null) : base(span)
    {
        Id = id; Name = name; ElementType = elementType; Elements = elements;
        Attributes = attributes ?? new AttributeCollection();
        // Spelling matches the PARSER's own vocabulary for the same construct
        // (B3 review M3: the bind statement types §SET as "HashSet<T>").
        Type = new NominalBoundType($"List<{elementType}>");
    }
}

/// <summary>#762 B3: set creation.</summary>
public sealed class BoundSetCreation : BoundExpression
{
    public string Id { get; }
    public string Name { get; }
    public string ElementType { get; }
    public IReadOnlyList<BoundExpression> Elements { get; }
    public AttributeCollection Attributes { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children => Elements;

    public BoundSetCreation(TextSpan span, string id, string name, string elementType,
        IReadOnlyList<BoundExpression> elements, AttributeCollection? attributes = null) : base(span)
    {
        Id = id; Name = name; ElementType = elementType; Elements = elements;
        Attributes = attributes ?? new AttributeCollection();
        // Spelling matches the PARSER's own vocabulary for the same construct
        // (B3 review M3: the bind statement types §SET as "HashSet<T>").
        Type = new NominalBoundType($"HashSet<{elementType}>");
    }
}

/// <summary>#762 B3: dictionary creation — entries are bound key/value pairs.</summary>
public sealed class BoundDictionaryCreation : BoundExpression
{
    public string Name { get; }
    public string KeyType { get; }
    public string ValueType { get; }
    public IReadOnlyList<BoundPair> Entries { get; }
    public AttributeCollection Attributes { get; }
    public override BoundType Type { get; }
    public string Id { get; }
    public override IReadOnlyList<BoundExpression> Children =>
        Entries.SelectMany(entry => new[] { entry.Key, entry.Value }).ToArray();

    public BoundDictionaryCreation(TextSpan span, string id, string name, string keyType,
        string valueType, IReadOnlyList<BoundPair> entries,
        AttributeCollection? attributes = null) : base(span)
    {
        Id = id; Name = name; KeyType = keyType; ValueType = valueType; Entries = entries;
        Attributes = attributes ?? new AttributeCollection();
        // No space: matches Parser.cs/RoslynSyntaxVisitor's "Dictionary<K,V>" (review M3).
        Type = new NominalBoundType($"Dictionary<{keyType},{valueType}>");
    }
}

/// <summary>#762 B3: collection membership test — BOOL; the collection itself is a NAME
/// (metadata, matching the AST shape), the probed key/value is a bound child.</summary>
public sealed class BoundCollectionContains : BoundExpression
{
    public string CollectionName { get; }
    public BoundExpression? Collection { get; }
    public BoundExpression KeyOrValue { get; }
    /// <summary>Value vs Key vs DictValue — THREE different operations (.Contains /
    /// .ContainsKey / .ContainsValue); dropping this was B3 review's CRITICAL.</summary>
    public Ast.ContainsMode Mode { get; }
    // The source stores the collection as a name. The binder also retains its resolved
    // expression when available so symbol-based liveness can see the receiver.
    public override BoundType Type { get; } = new NominalBoundType("BOOL");
    public override IReadOnlyList<BoundExpression> Children =>
        Collection == null ? [KeyOrValue] : [Collection, KeyOrValue];

    public BoundCollectionContains(TextSpan span, string collectionName,
        BoundExpression keyOrValue, Ast.ContainsMode mode,
        BoundExpression? collection = null) : base(span)
    {
        CollectionName = collectionName;
        Collection = collection;
        KeyOrValue = keyOrValue;
        Mode = mode;
    }
}

/// <summary>#762 B3: collection count — INT.</summary>
public sealed class BoundCollectionCount : BoundExpression
{
    public BoundExpression Collection { get; }
    public override BoundType Type { get; } = new NominalBoundType("INT");
    public override IReadOnlyList<BoundExpression> Children => [Collection];

    public BoundCollectionCount(TextSpan span, BoundExpression collection) : base(span)
        => Collection = collection;
}

/// <summary>#762 B3: tuple literal.</summary>
public sealed class BoundTupleLiteral : BoundExpression
{
    public IReadOnlyList<BoundExpression> Elements { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children => Elements;

    public BoundTupleLiteral(TextSpan span, IReadOnlyList<BoundExpression> elements) : base(span)
    {
        Elements = elements;
        // Element types composed rather than discarded (review M3).
        Type = new NominalBoundType($"Tuple<{string.Join(",", elements.Select(e => e.Type.DisplayString))}>");
    }
}

/// <summary>
/// Bound break statement (exits the enclosing loop).
/// </summary>
public sealed class BoundBreakStatement : BoundStatement
{
    public BoundBreakStatement(TextSpan span) : base(span) { }
}

/// <summary>
/// Bound continue statement (jumps to next loop iteration).
/// </summary>
public sealed class BoundContinueStatement : BoundStatement
{
    public BoundContinueStatement(TextSpan span) : base(span) { }
}

/// <summary>
/// Bound goto statement (jumps to a label).
/// </summary>
public sealed class BoundGotoStatement : BoundStatement
{
    public string Label { get; }
    public BoundGotoStatement(TextSpan span, string label) : base(span) { Label = label; }
}

/// <summary>
/// Bound label statement (defines a label).
/// </summary>
public sealed class BoundLabelStatement : BoundStatement
{
    public string Label { get; }
    public BoundLabelStatement(TextSpan span, string label) : base(span) { Label = label; }
}

/// <summary>
/// Bound try statement with catch clauses and optional finally.
/// </summary>
public sealed class BoundTryStatement : BoundStatement
{
    public IReadOnlyList<BoundStatement> TryBody { get; }
    public IReadOnlyList<BoundCatchClause> CatchClauses { get; }
    public IReadOnlyList<BoundStatement>? FinallyBody { get; }
    public override IEnumerable<BoundNode> ChildNodes
    {
        get
        {
            foreach (var statement in TryBody)
                yield return statement;
            foreach (var clause in CatchClauses)
                yield return clause;
            if (FinallyBody != null)
            {
                foreach (var statement in FinallyBody)
                    yield return statement;
            }
        }
    }

    public BoundTryStatement(
        TextSpan span,
        IReadOnlyList<BoundStatement> tryBody,
        IReadOnlyList<BoundCatchClause> catchClauses,
        IReadOnlyList<BoundStatement>? finallyBody)
        : base(span)
    {
        TryBody = tryBody;
        CatchClauses = catchClauses;
        FinallyBody = finallyBody;
    }
}

/// <summary>
/// Bound catch clause for exception handling.
/// </summary>
public sealed class BoundCatchClause : BoundNode
{
    /// <summary>
    /// The exception type to catch (null for catch-all).
    /// </summary>
    public string? ExceptionTypeName { get; }

    /// <summary>
    /// The variable to bind the caught exception to (null if not binding).
    /// </summary>
    public VariableSymbol? ExceptionVariable { get; }

    /// <summary>
    /// The body of the catch clause.
    /// </summary>
    public IReadOnlyList<BoundStatement> Body { get; }
    public BoundExpression? Filter { get; }
    public override IEnumerable<BoundNode> ChildNodes =>
        Filter is null ? Body : [Filter, .. Body];

    public BoundCatchClause(
        TextSpan span,
        string? exceptionTypeName,
        VariableSymbol? exceptionVariable,
        IReadOnlyList<BoundStatement> body,
        BoundExpression? filter = null)
        : base(span)
    {
        ExceptionTypeName = exceptionTypeName;
        ExceptionVariable = exceptionVariable;
        Body = body;
        Filter = filter;
    }
}

/// <summary>
/// Bound match statement (pattern matching).
/// </summary>
public sealed class BoundMatchStatement : BoundStatement
{
    /// <summary>
    /// The expression being matched against.
    /// </summary>
    public BoundExpression Target { get; }

    /// <summary>
    /// The match cases.
    /// </summary>
    public IReadOnlyList<BoundMatchCase> Cases { get; }
    public override IEnumerable<BoundNode> ChildNodes => [Target, .. Cases];

    public BoundMatchStatement(
        TextSpan span,
        BoundExpression target,
        IReadOnlyList<BoundMatchCase> cases)
        : base(span)
    {
        Target = target;
        Cases = cases;
    }
}

/// <summary>
/// Structural representation of a pattern. Pattern metadata and all expression
/// payloads/subpatterns remain reachable without pretending a pattern is an
/// ordinary value expression.
/// </summary>
public sealed class BoundPattern : BoundNode
{
    public string Kind { get; }
    public IReadOnlyDictionary<string, object?> Metadata { get; }
    public IReadOnlyList<BoundPattern> Patterns { get; }
    public IReadOnlyList<BoundExpression> Expressions { get; }
    public override IEnumerable<BoundNode> ChildNodes => Patterns.Cast<BoundNode>().Concat(Expressions);

    public BoundPattern(
        TextSpan span,
        string kind,
        IReadOnlyDictionary<string, object?>? metadata = null,
        IReadOnlyList<BoundPattern>? patterns = null,
        IReadOnlyList<BoundExpression>? expressions = null)
        : base(span)
    {
        Kind = kind ?? throw new ArgumentNullException(nameof(kind));
        Metadata = metadata ?? new Dictionary<string, object?>();
        Patterns = patterns ?? Array.Empty<BoundPattern>();
        Expressions = expressions ?? Array.Empty<BoundExpression>();
    }
}

/// <summary>
/// A case in a match statement or expression.
/// </summary>
public sealed class BoundMatchCase : BoundNode
{
    public BoundPattern Pattern { get; }
    public bool IsDefault { get; }
    public BoundExpression? Guard { get; }
    public IReadOnlyList<BoundStatement> Body { get; }
    public BoundExpression? Result { get; }
    public override IEnumerable<BoundNode> ChildNodes
    {
        get
        {
            yield return Pattern;
            if (Guard != null)
                yield return Guard;
            foreach (var statement in Body)
                yield return statement;
            if (Result != null
                && !Body.OfType<BoundReturnStatement>()
                    .Any(statement => ReferenceEquals(statement.Expression, Result)))
            {
                yield return Result;
            }
        }
    }

    public BoundMatchCase(
        TextSpan span,
        BoundPattern pattern,
        bool isDefault,
        BoundExpression? guard,
        IReadOnlyList<BoundStatement> body,
        BoundExpression? result = null)
        : base(span)
    {
        Pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));
        IsDefault = isDefault;
        Guard = guard;
        Body = body;
        Result = result;
    }
}

/// <summary>
/// Bound proof obligation statement.
/// </summary>
public sealed class BoundProofObligation : BoundStatement
{
    public string Id { get; }
    public string? Description { get; }
    public BoundExpression Condition { get; }
    public override IEnumerable<BoundNode> ChildNodes => [Condition];

    public BoundProofObligation(TextSpan span, string id, string? description, BoundExpression condition)
        : base(span)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Condition = condition ?? throw new ArgumentNullException(nameof(condition));
        Description = description;
    }
}

// ===== Class member analysis: new statement types =====

/// <summary>
/// Placeholder for statement types the Binder cannot fully bind.
/// Preserved in the bound tree so the CFG and dataflow analyses can account for it.
///
/// CFG model: two successors — fall-through and function-exit (may throw/return).
/// A new block is created after the unsupported statement so later statements don't
/// share the exit edge.
///
/// Dataflow model: no definitions, no uses (empty def/use sets). This is NOT conservative —
/// an opaque statement may define or use variables we can't see. The practical trade-off:
/// may-define-all/may-use-all would suppress nearly all findings in any function with an
/// unsupported statement. The current model may produce false positives (dead stores that the
/// opaque statement reads) and false negatives (defs we miss). This is best-effort.
/// </summary>
/// <summary>
/// #1678: a statement-level <c>§PP</c> (<c>#if</c>) block. Its branches are bound (so the binder's
/// scopes, read-only checks and deferred-callable effects see them), but <see cref="BoundNode.ChildNodes"/>
/// is empty: analysis passes treat the block as opaque, as they did before it was bound.
/// </summary>
public sealed class BoundPreprocessorBlock : BoundStatement
{
    public IReadOnlyList<IReadOnlyList<BoundStatement>> Branches { get; }

    public BoundPreprocessorBlock(TextSpan span, IReadOnlyList<IReadOnlyList<BoundStatement>> branches) : base(span)
    {
        Branches = branches ?? throw new ArgumentNullException(nameof(branches));
    }
}

public sealed class BoundUnsupportedStatement : BoundStatement
{
    public string NodeTypeName { get; }

    public BoundUnsupportedStatement(TextSpan span, string nodeTypeName) : base(span)
    {
        NodeTypeName = nodeTypeName ?? throw new ArgumentNullException(nameof(nodeTypeName));
    }
}

/// <summary>
/// Bound assignment statement: target = value.
/// </summary>
public sealed class BoundAssignmentStatement : BoundStatement
{
    public BoundExpression Target { get; }
    public BoundExpression Value { get; }
    public override IEnumerable<BoundNode> ChildNodes => [Target, Value];
    internal override BoundExpression DirectWriteTarget => Target;

    public BoundAssignmentStatement(TextSpan span, BoundExpression target, BoundExpression value)
        : base(span)
    {
        Target = target ?? throw new ArgumentNullException(nameof(target));
        Value = value ?? throw new ArgumentNullException(nameof(value));
    }
}

/// <summary>
/// Bound compound assignment statement: target op= value.
/// </summary>
public sealed class BoundCompoundAssignment : BoundStatement
{
    public BoundExpression Target { get; }
    public Ast.CompoundAssignmentOperator Operator { get; }
    public BoundExpression Value { get; }
    public override IEnumerable<BoundNode> ChildNodes => [Target, Value];
    internal override BoundExpression DirectWriteTarget => Target;

    public BoundCompoundAssignment(TextSpan span, BoundExpression target, Ast.CompoundAssignmentOperator op, BoundExpression value)
        : base(span)
    {
        Target = target ?? throw new ArgumentNullException(nameof(target));
        Operator = op;
        Value = value ?? throw new ArgumentNullException(nameof(value));
    }
}

/// <summary>
/// Bound foreach statement: foreach (var item in collection) { body }.
/// </summary>
public sealed class BoundForeachStatement : BoundLoopStatement
{
    public VariableSymbol LoopVariable { get; }
    public VariableSymbol? DeconstructionVariable { get; }
    public BoundExpression Collection { get; }
    public IReadOnlyList<BoundStatement> Body { get; }
    public override IEnumerable<BoundNode> ChildNodes => [.. Invariants, Collection, .. Body];

    public BoundForeachStatement(TextSpan span, VariableSymbol loopVariable, BoundExpression collection,
        IReadOnlyList<BoundStatement> body, VariableSymbol? deconstructionVariable = null)
        : base(span)
    {
        LoopVariable = loopVariable ?? throw new ArgumentNullException(nameof(loopVariable));
        DeconstructionVariable = deconstructionVariable;
        Collection = collection ?? throw new ArgumentNullException(nameof(collection));
        Body = body ?? throw new ArgumentNullException(nameof(body));
    }
}

/// <summary>
/// Bound using statement: using (var resource = expr) { body }.
/// </summary>
public sealed class BoundUsingStatement : BoundStatement
{
    public VariableSymbol? Resource { get; }
    public BoundExpression ResourceExpression { get; }
    public IReadOnlyList<BoundStatement> Body { get; }
    public override IEnumerable<BoundNode> ChildNodes => [ResourceExpression, .. Body];

    public BoundUsingStatement(TextSpan span, VariableSymbol? resource, BoundExpression resourceExpression, IReadOnlyList<BoundStatement> body)
        : base(span)
    {
        Resource = resource;
        ResourceExpression = resourceExpression ?? throw new ArgumentNullException(nameof(resourceExpression));
        Body = body ?? throw new ArgumentNullException(nameof(body));
    }
}

/// <summary>
/// Bound throw statement: throw expr.
/// </summary>
public sealed class BoundThrowStatement : BoundStatement
{
    public BoundExpression? Expression { get; }
    public override IEnumerable<BoundNode> ChildNodes =>
        Expression != null ? [Expression] : Array.Empty<BoundNode>();

    public BoundThrowStatement(TextSpan span, BoundExpression? expression) : base(span)
    {
        Expression = expression;
    }
}

/// <summary>
/// Bound do-while statement: do { body } while (condition).
/// </summary>
public sealed class BoundDoWhileStatement : BoundLoopStatement
{
    public BoundExpression Condition { get; }
    public IReadOnlyList<BoundStatement> Body { get; }
    public override IEnumerable<BoundNode> ChildNodes => [.. Invariants, .. Body, Condition];

    public BoundDoWhileStatement(TextSpan span, BoundExpression condition, IReadOnlyList<BoundStatement> body)
        : base(span)
    {
        Condition = condition ?? throw new ArgumentNullException(nameof(condition));
        Body = body ?? throw new ArgumentNullException(nameof(body));
    }
}

/// <summary>
/// Bound expression statement: expr; (standalone expression evaluated for side effects).
/// </summary>
public sealed class BoundExpressionStatement : BoundStatement
{
    public BoundExpression Expression { get; }
    public override IEnumerable<BoundNode> ChildNodes => [Expression];

    public BoundExpressionStatement(TextSpan span, BoundExpression expression) : base(span)
    {
        Expression = expression ?? throw new ArgumentNullException(nameof(expression));
    }
}

// ===== Class member analysis: new expression types =====

/// <summary>
/// Bound 'this' expression. Carries the class name as its type.
/// </summary>
public sealed class BoundThisExpression : BoundExpression
{
    public override BoundType Type { get; }

    public BoundThisExpression(TextSpan span, string className, BoundType? typeOverride = null) : base(span)
    {
        Type = typeOverride ?? new NominalBoundType(
            className ?? "UNKNOWN",
            BoundTypes.NullableAnnotation.NotAnnotated);
    }
}

/// <summary>
/// Bound 'base' expression.
/// </summary>
public sealed class BoundBaseExpression : BoundExpression
{
    public override BoundType Type { get; }

    public BoundBaseExpression(TextSpan span, string typeName = "OBJECT") : base(span)
    {
        Type = new NominalBoundType(
            typeName,
            BoundTypes.NullableAnnotation.NotAnnotated);
    }
}

/// <summary>
/// Bound field access expression: target.fieldName.
/// </summary>
public sealed class BoundFieldAccessExpression : BoundExpression, IBoundStorageExpression
{
    private BoundType _type;
    internal bool IsTupleElementRead { get; init; }
    internal bool IsAnonymousPropertyRead { get; init; }
    internal ClassDefinitionNode? SourceStaticFieldOwner { get; init; }
    internal Microsoft.CodeAnalysis.ISymbol? ResolvedMetadataMember { get; init; }
    /// <summary>#943: a metadata member whose read is unsupported here (the result stays unresolved).</summary>
    internal Microsoft.CodeAnalysis.ISymbol? UnsupportedMetadataMember { get; init; }
    public BoundExpression Target { get; }
    public string FieldName { get; }
    public TextSpan FieldNameSpan { get; }
    public VariableSymbol? ResolvedField { get; }
    public IReadOnlyList<VariableSymbol> ResolvedFields { get; }
    public SymbolId? ResolvedSymbolId => ResolvedField?.Id;
    public override BoundType Type => _type;
    public override IReadOnlyList<BoundExpression> Children { get; }
    VariableSymbol? IBoundStorageExpression.ReferencedStorage =>
        ResolvedFields is [var member] ? member : null;
    IReadOnlyList<VariableSymbol> IBoundStorageExpression.ResolvedStorageCandidates => ResolvedFields;

    BoundExpression IBoundStorageExpression.WithFlowType(NominalBoundType type)
    {
        var copy = (BoundFieldAccessExpression)MemberwiseClone();
        copy._type = type;
        return copy;
    }

    public BoundFieldAccessExpression(
        TextSpan span,
        BoundExpression target,
        string fieldName,
        string? typeName,
        VariableSymbol? resolvedField = null,
        TextSpan? fieldNameSpan = null,
        IReadOnlyList<VariableSymbol>? resolvedFields = null,
        BoundType? resolvedType = null)
        : base(span)
    {
        Target = target ?? throw new ArgumentNullException(nameof(target));
        FieldName = fieldName ?? throw new ArgumentNullException(nameof(fieldName));
        FieldNameSpan = fieldNameSpan ?? span;
        // v0.15 E1 slice 2a: resolvedType lets the binder say "I cannot type this
        // member" with an UnresolvedBoundType instead of the OBJECT guess. Null
        // (the default) keeps every pre-existing construction byte-identical.
        _type = resolvedType ?? new NominalBoundType(typeName ?? "OBJECT");
        ResolvedField = resolvedField;
        ResolvedFields = resolvedFields
            ?? (resolvedField == null ? Array.Empty<VariableSymbol>() : [resolvedField]);
        Children = [target];
    }
}

/// <summary>
/// v0.15 E1 slice 2a — a receiver written as a *type*, not a value:
/// <c>System.Console.WriteLine</c>, <c>OrderRepo.Create</c>. It exists so
/// <see cref="BoundCallStatement.Receiver"/> / <see cref="BoundCallExpression.Receiver"/>
/// can be a real <see cref="BoundExpression"/> for every dotted shape the binder
/// vouches for, instead of consumers re-deriving the distinction from
/// <c>ReceiverTypeSymbol</c> / <c>ResolvedTypeName</c> strings.
///
/// <para><see cref="Type"/> is the receiver *type itself* (there is no value of
/// that type here), or an <see cref="UnresolvedBoundType"/> when the binder could
/// not name it. <see cref="BoundType.FullyQualifiedName"/> is the identity
/// downstream analyses key on — deliberately not re-normalized, so it is
/// exactly the name the binder assigned.</para>
/// </summary>
public sealed class BoundTypeReferenceExpression : BoundExpression
{
    /// <summary>The receiver exactly as written in source (<c>System.IO.File</c>).</summary>
    public string Name { get; }
    public TypeSymbol? ResolvedType { get; }
    public SymbolId? ResolvedTypeSymbolId => ResolvedType?.Id;
    public override BoundType Type { get; }

    public BoundTypeReferenceExpression(
        TextSpan span,
        string name,
        BoundType type,
        TypeSymbol? resolvedType = null)
        : base(span)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Type = type ?? throw new ArgumentNullException(nameof(type));
        ResolvedType = resolvedType;
    }
}

public sealed class BoundObjectInitializer : BoundNode
{
    public string MemberName { get; }
    public BoundExpression Value { get; }
    public override IEnumerable<BoundNode> ChildNodes => [Value];

    public BoundObjectInitializer(TextSpan span, string memberName, BoundExpression value)
        : base(span)
    {
        MemberName = memberName ?? throw new ArgumentNullException(nameof(memberName));
        Value = value ?? throw new ArgumentNullException(nameof(value));
    }
}

public sealed class BoundTypeReference
{
    public string Name { get; }
    public TextSpan Span { get; }
    public TypeSymbol? ResolvedType { get; }
    public SymbolId? ResolvedTypeSymbolId => ResolvedType?.Id;
    public IReadOnlyList<BoundTypeReference> TypeArguments { get; }

    public BoundTypeReference(
        string name,
        TextSpan span,
        TypeSymbol? resolvedType,
        IReadOnlyList<BoundTypeReference>? typeArguments = null)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Span = span;
        ResolvedType = resolvedType;
        TypeArguments = typeArguments ?? Array.Empty<BoundTypeReference>();
    }
}

/// <summary>
/// Bound new expression: new TypeName(args).
/// </summary>
public sealed class BoundNewExpression : BoundExpression
{
    public IReadOnlyList<BoundCallExpression> CollectionInitializers { get; }
    public override BoundType Type { get; }
    public TextSpan TypeNameSpan { get; }
    public BoundTypeReference TypeReference { get; }
    public IReadOnlyList<BoundExpression> Arguments { get; }
    public IReadOnlyList<string?>? ArgumentNames { get; }
    public IReadOnlyList<string> TypeArguments { get; }
    public IReadOnlyList<BoundObjectInitializer> Initializers { get; }
    public FunctionSymbol? ResolvedConstructor { get; }
    public IReadOnlyList<FunctionSymbol> ResolvedConstructors { get; }
    public TypeSymbol? ResolvedType { get; }
    public SymbolId? ResolvedConstructorSymbolId => ResolvedConstructor?.Id;
    public SymbolId? ResolvedTypeSymbolId => ResolvedType?.Id;
    public override IReadOnlyList<BoundExpression> Children { get; }
    public override IEnumerable<BoundNode> ChildNodes =>
        Arguments.Cast<BoundNode>().Concat(Initializers).Concat(CollectionInitializers);

    public BoundNewExpression(TextSpan span, string typeName, IReadOnlyList<BoundExpression> arguments)
        : this(
            span,
            typeName,
            Array.Empty<string>(),
            arguments,
            Array.Empty<BoundObjectInitializer>(),
            typeNameSpan: span)
    {
    }

    public BoundNewExpression(
        TextSpan span,
        string typeName,
        IReadOnlyList<string> typeArguments,
        IReadOnlyList<BoundExpression> arguments,
        IReadOnlyList<BoundObjectInitializer> initializers,
        FunctionSymbol? resolvedConstructor = null,
        TypeSymbol? resolvedType = null,
        TextSpan? typeNameSpan = null,
        IReadOnlyList<FunctionSymbol>? resolvedConstructors = null,
        BoundTypeReference? typeReference = null,
        IReadOnlyList<string?>? argumentNames = null,
        Microsoft.CodeAnalysis.INamedTypeSymbol? resolvedMetadataType = null,
        IReadOnlyList<BoundCallExpression>? collectionInitializers = null)
        : base(span)
    {
        // v0.14 nullability §NEW annotation flow — a `§NEW{Foo}` expression
        // returns a freshly-constructed instance and is provably non-null by
        // .NET/Calor semantics. Stamp `NotAnnotated` here rather than the
        // default `Oblivious` so downstream Calor0272/Calor0273/Calor0274
        // checks recognize `§B{b:Foo} §NEW{Foo}` as safe. DisplayString is
        // preserved (F-3B discipline): the raw `typeName` string flows
        // through unchanged. This does NOT affect constructor dispatch or
        // overload resolution — it is a type-annotation-channel-only change.
        Type = new NominalBoundType(typeName ?? "OBJECT", NullableAnnotation.NotAnnotated,
            roslynSymbol: resolvedMetadataType);
        TypeNameSpan = typeNameSpan ?? span;
        TypeArguments = typeArguments ?? Array.Empty<string>();
        Arguments = arguments ?? Array.Empty<BoundExpression>();
        if (argumentNames != null && argumentNames.Count != Arguments.Count)
            throw new ArgumentException("Argument names must align with constructor arguments.", nameof(argumentNames));
        ArgumentNames = argumentNames;
        Initializers = initializers ?? Array.Empty<BoundObjectInitializer>();
        CollectionInitializers = collectionInitializers ?? Array.Empty<BoundCallExpression>();
        ResolvedConstructor = resolvedConstructor;
        ResolvedConstructors = resolvedConstructors
            ?? (resolvedConstructor == null ? Array.Empty<FunctionSymbol>() : [resolvedConstructor]);
        TypeReference = typeReference ?? new BoundTypeReference(
            Type.DisplayString,
            TypeNameSpan,
            resolvedType,
            TypeArguments
                .Select(argument => new BoundTypeReference(
                    argument,
                    TextSpan.Empty,
                    resolvedType: null))
                .ToArray());
        ResolvedType = resolvedType ?? TypeReference.ResolvedType;
        Children = [.. Arguments, .. Initializers.Select(initializer => initializer.Value), .. CollectionInitializers];
    }
}

/// <summary>Expression-local transfers; these do not narrow variables or change declared types.</summary>
internal static class ExpressionResultTypes
{
    internal static bool IsNever(BoundType type) =>
        type is NominalBoundType { QualifiedName: "NEVER" };

    internal static BoundType Join(string resultName, IEnumerable<BoundExpression> alternatives)
    {
        var returning = alternatives.Where(expression => !IsNever(expression.Type)).ToArray();
        if (returning.Length == 0)
            return new NominalBoundType("NEVER", NullableAnnotation.NotAnnotated);

        var annotations = returning.Select(expression => NullabilityChecker.GetAnnotation(expression.Type)).ToArray();
        var annotation = annotations.Contains(NullableAnnotation.Annotated)
            ? NullableAnnotation.Annotated
            : annotations.All(value => value == NullableAnnotation.NotAnnotated)
                ? NullableAnnotation.NotAnnotated
                : NullableAnnotation.Oblivious;
        return PreserveIdentity(resultName, annotation,
            returning.Where(expression => expression is not BoundNullLiteral).Select(expression => expression.Type).ToArray());
    }

    internal static BoundType Coalesce(string resultName, BoundExpression left, BoundExpression right) =>
        Coalesce(resultName, left.Type, right.Type,
            new[] { left, right }.Where(expression => expression is not BoundNullLiteral)
                .Select(expression => expression.Type).ToArray());

    internal static BoundType Coalesce(string resultName, BoundType left, BoundType right) =>
        Coalesce(resultName, left, right, [left, right]);

    private static BoundType Coalesce(
        string resultName, BoundType left, BoundType right, IReadOnlyList<BoundType> alternatives)
    {
        if (IsNever(left))
            return left;
        var annotation = IsNever(right)
            || NullabilityChecker.GetAnnotation(left) == NullableAnnotation.NotAnnotated
                ? NullableAnnotation.NotAnnotated
                : NullabilityChecker.GetAnnotation(right) ?? NullableAnnotation.Oblivious;
        return PreserveIdentity(resultName, annotation, alternatives);
    }

    private static BoundType PreserveIdentity(
        string resultName, NullableAnnotation annotation, IReadOnlyList<BoundType> alternatives)
    {
        var candidates = alternatives.Where(type => !IsNever(type)).OfType<NominalBoundType>().ToArray();
        var identity = candidates.FirstOrDefault(type => type.IsKnownReferenceType);
        if (identity is not null && (candidates.Length != alternatives.Count(type => !IsNever(type))
            || candidates.Any(type => !identity.HasSameUnderlyingReferenceType(type))
            || ReferenceName(identity.QualifiedName) != ReferenceName(resultName)))
            identity = null;
        return new NominalBoundType(resultName, annotation, identity?.Declaration, identity?.RoslynSymbol);
    }

    private static string ReferenceName(string name) =>
        TypeIdentity.Canonicalize(Parsing.AttributeHelper.TryUnwrapNullableAnnotation(name, out var inner) ? inner : name);
}

/// <summary>
/// Bound conditional expression: condition ? whenTrue : whenFalse.
/// </summary>
public sealed class BoundConditionalExpression : BoundExpression
{
    public BoundExpression Condition { get; }
    public BoundExpression WhenTrue { get; }
    public BoundExpression WhenFalse { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children { get; }

    public BoundConditionalExpression(TextSpan span, BoundExpression condition, BoundExpression whenTrue, BoundExpression whenFalse)
        : this(
            span,
            condition,
            whenTrue,
            whenFalse,
            // S7 batch-1: migrated from whenTrue.TypeName / whenFalse.TypeName
            // to Type.DisplayString. Behavior byte-identical (V-1's corpus
            // byte-identity test pins this invariant). Drops 2 sites off
            // F-3's ratchet.
            string.Equals(whenTrue.Type.DisplayString, whenFalse.Type.DisplayString, StringComparison.OrdinalIgnoreCase)
                ? whenTrue.Type.DisplayString
                : whenTrue.Type.DisplayString == "NEVER"
                    ? whenFalse.Type.DisplayString
                    : whenFalse.Type.DisplayString == "NEVER"
                        ? whenTrue.Type.DisplayString
                        : "OBJECT")
    {
    }

    public BoundConditionalExpression(
        TextSpan span,
        BoundExpression condition,
        BoundExpression whenTrue,
        BoundExpression whenFalse,
        string resultType)
        : base(span)
    {
        Condition = condition ?? throw new ArgumentNullException(nameof(condition));
        WhenTrue = whenTrue ?? throw new ArgumentNullException(nameof(whenTrue));
        WhenFalse = whenFalse ?? throw new ArgumentNullException(nameof(whenFalse));
        if (resultType is null) throw new ArgumentNullException(nameof(resultType));
        var shape = NullabilityResultTypes.Join([whenTrue, whenFalse]);
        Type = shape ?? ExpressionResultTypes.Join(resultType, [whenTrue, whenFalse]);
        HasUnknownInferredType = whenTrue.HasUnknownInferredType || whenFalse.HasUnknownInferredType;
        MethodInputArrayType = shape as ArrayBoundType;
        GenericNullabilityType = shape as GenericInstantiationBoundType;
        Children = [condition, whenTrue, whenFalse];
    }
}

/// <summary>
/// General non-lossy shape for expression families whose important semantics are
/// their exact AST kind, explicit type, metadata, and evaluated child expressions.
/// </summary>
public class BoundStructuralExpression : BoundExpression
{
    public string NodeTypeName { get; }
    public override BoundType Type { get; }
    public IReadOnlyDictionary<string, object?> Metadata { get; }
    public override IReadOnlyList<BoundExpression> Children { get; }
    public override IReadOnlyList<BoundExpression> DeferredChildren { get; }

    public BoundStructuralExpression(
        TextSpan span,
        string nodeTypeName,
        string typeName,
        IReadOnlyList<BoundExpression>? children = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        IReadOnlyList<BoundExpression>? deferredChildren = null,
        NullableAnnotation typeAnnotation = NullableAnnotation.Oblivious)
        : this(span, nodeTypeName, typeName, children, metadata, deferredChildren, typeAnnotation, null)
    {
    }

    internal BoundStructuralExpression(
        TextSpan span,
        string nodeTypeName,
        string typeName,
        IReadOnlyList<BoundExpression>? children,
        IReadOnlyDictionary<string, object?>? metadata,
        IReadOnlyList<BoundExpression>? deferredChildren,
        NullableAnnotation typeAnnotation,
        BoundType? resultType)
        : base(span)
    {
        NodeTypeName = nodeTypeName ?? throw new ArgumentNullException(nameof(nodeTypeName));
        if (typeName is null) throw new ArgumentNullException(nameof(typeName));
        Type = resultType ?? new NominalBoundType(typeName, typeAnnotation);
        Children = children ?? Array.Empty<BoundExpression>();
        Metadata = metadata ?? new Dictionary<string, object?>();
        DeferredChildren = deferredChildren ?? Array.Empty<BoundExpression>();
    }
}

/// <summary>A lifted result with a separately typed, conditionally evaluated continuation.</summary>
public sealed class BoundConditionalAccessExpression : BoundStructuralExpression
{
    public BoundExpression Receiver { get; }
    public BoundExpression WhenNotNull { get; }

    internal BoundConditionalAccessExpression(
        TextSpan span, BoundExpression receiver, BoundExpression whenNotNull, BoundType resultType)
        : base(span, nameof(NullConditionalNode), resultType.DisplayString,
            [receiver, whenNotNull], metadata: null, deferredChildren: [whenNotNull],
            NullableAnnotation.Oblivious, resultType)
    {
        Receiver = receiver;
        WhenNotNull = whenNotNull;
        HasUnknownInferredType = receiver.HasUnknownInferredType || whenNotNull.HasUnknownInferredType;
        MethodInputArrayType = resultType as ArrayBoundType;
        GenericNullabilityType = resultType as GenericInstantiationBoundType;
    }
}

/// <summary>
/// Structurally retained expression whose full semantic interpretation is not
/// available to analysis yet.
/// </summary>
public class BoundUnsupportedExpression : BoundStructuralExpression
{
    public string Reason { get; }

    public BoundUnsupportedExpression(
        TextSpan span,
        string nodeTypeName,
        string typeName,
        IReadOnlyList<BoundExpression>? children = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        string reason = "Analysis support is incomplete")
        : base(span, nodeTypeName, typeName, children, metadata)
    {
        Reason = reason;
    }
}

/// <summary>
/// Opaque source-language interop expression. Original source and feature
/// metadata are retained exactly.
/// </summary>
public sealed class BoundInteropExpression : BoundStructuralExpression
{
    public string SourceText { get; }

    public BoundInteropExpression(
        TextSpan span,
        string nodeTypeName,
        string sourceText,
        string typeName,
        IReadOnlyList<BoundExpression>? children = null,
        IReadOnlyDictionary<string, object?>? metadata = null)
        : base(span, nodeTypeName, typeName, children, metadata)
    {
        SourceText = sourceText ?? throw new ArgumentNullException(nameof(sourceText));
    }
}

/// <summary>
/// Bound cast, as, or is operation. The operand and target type are never erased.
/// </summary>
public sealed class BoundTypeOperationExpression : BoundExpression
{
    public TypeOp Operation { get; }
    public BoundExpression Operand { get; }
    public string TargetType { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children { get; }

    public BoundTypeOperationExpression(
        TextSpan span,
        TypeOp operation,
        BoundExpression operand,
        string targetType,
        NullableAnnotation nullableAnnotation = NullableAnnotation.Oblivious,
        BoundType? resolvedType = null)
        : base(span)
    {
        Operation = operation;
        Operand = operand ?? throw new ArgumentNullException(nameof(operand));
        TargetType = targetType ?? throw new ArgumentNullException(nameof(targetType));
        Type = resolvedType ?? new NominalBoundType(
            operation == TypeOp.Is ? "BOOL" : targetType,
            operation == TypeOp.Is ? NullableAnnotation.NotAnnotated : nullableAnnotation);
        Children = [operand];
    }
}

/// <summary>
/// Bound declaration/type pattern test.
/// </summary>
public sealed class BoundIsPatternExpression : BoundExpression
{
    public BoundExpression Operand { get; }
    public string TargetType { get; }
    public string? VariableName { get; }
    public VariableSymbol? Binding { get; init; }
    public override BoundType Type { get; } = new NominalBoundType("BOOL");
    public override IReadOnlyList<BoundExpression> Children { get; }

    public BoundIsPatternExpression(
        TextSpan span,
        BoundExpression operand,
        string targetType,
        string? variableName)
        : base(span)
    {
        Operand = operand ?? throw new ArgumentNullException(nameof(operand));
        TargetType = targetType ?? throw new ArgumentNullException(nameof(targetType));
        VariableName = variableName;
        Children = [operand];
    }
}

/// <summary>
/// Bound single- or multi-dimensional index operation.
/// </summary>
public sealed class BoundArrayAccessExpression : BoundExpression
{
    public BoundExpression Array { get; }
    public IReadOnlyList<BoundExpression> Indices { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children { get; }

    public BoundArrayAccessExpression(
        TextSpan span,
        BoundExpression array,
        IReadOnlyList<BoundExpression> indices,
        string typeName)
        : base(span)
    {
        Array = array ?? throw new ArgumentNullException(nameof(array));
        Indices = indices ?? throw new ArgumentNullException(nameof(indices));
        Type = new NominalBoundType(typeName ?? throw new ArgumentNullException(nameof(typeName)));
        Children = [array, .. indices];
    }
}

/// <summary>
/// A call whose callee is itself an expression. It remains structurally visible
/// and can gain resolved symbol identity in the subsequent overload slice.
/// </summary>
public sealed class BoundExpressionCallExpression : BoundUnsupportedExpression
{
    public BoundExpression TargetExpression { get; }
    public IReadOnlyList<BoundExpression> Arguments { get; }

    public BoundExpressionCallExpression(
        TextSpan span,
        BoundExpression targetExpression,
        IReadOnlyList<BoundExpression> arguments,
        string typeName = "OBJECT")
        : base(
            span,
            nameof(ExpressionCallNode),
            typeName,
            [targetExpression, .. arguments],
            reason: "Expression-target call resolution is deferred to the overload/SymbolId slice")
    {
        TargetExpression = targetExpression ?? throw new ArgumentNullException(nameof(targetExpression));
        Arguments = arguments ?? throw new ArgumentNullException(nameof(arguments));
    }
}

public sealed class BoundInterpolatedStringPart : BoundNode
{
    public string? Text { get; }
    public BoundExpression? Expression { get; }
    public string? FormatSpecifier { get; }
    public string? AlignmentClause { get; }
    public override IEnumerable<BoundNode> ChildNodes =>
        Expression != null ? [Expression] : Array.Empty<BoundNode>();

    public BoundInterpolatedStringPart(
        TextSpan span,
        string? text,
        BoundExpression? expression,
        string? formatSpecifier = null,
        string? alignmentClause = null)
        : base(span)
    {
        Text = text;
        Expression = expression;
        FormatSpecifier = formatSpecifier;
        AlignmentClause = alignmentClause;
    }
}

public sealed class BoundInterpolatedStringExpression : BoundExpression
{
    public IReadOnlyList<BoundInterpolatedStringPart> Parts { get; }
    // Interpolated strings are provably non-null (Calor-native literal).
    // See BoundStringLiteral for the D3-motivated NotAnnotated default.
    public override BoundType Type { get; } =
        new NominalBoundType("STRING", NullableAnnotation.NotAnnotated);
    public override IReadOnlyList<BoundExpression> Children { get; }
    public override IEnumerable<BoundNode> ChildNodes => Parts;

    public BoundInterpolatedStringExpression(
        TextSpan span,
        IReadOnlyList<BoundInterpolatedStringPart> parts)
        : base(span)
    {
        Parts = parts ?? throw new ArgumentNullException(nameof(parts));
        Children = parts
            .Where(part => part.Expression != null)
            .Select(part => part.Expression!)
            .ToArray();
    }
}

public sealed class BoundLambdaExpression : BoundExpression
{
    internal CallableMutationSummary CallableEffects { get; init; } = CallableMutationSummary.Empty;
    public string Id { get; }
    public IReadOnlyList<VariableSymbol> Parameters { get; }
    public EffectsNode? Effects { get; }
    public IReadOnlyList<string> DeclaredEffects { get; }
    public AttributeCollection Attributes { get; }
    public bool IsAsync { get; }
    public bool IsStatic { get; }
    public BoundExpression? ExpressionBody { get; }
    public IReadOnlyList<BoundStatement>? StatementBody { get; }
    internal IReadOnlySet<VariableSymbol> DeferredMutations { get; }
    public string ReturnTypeName { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children { get; }
    public override IReadOnlyList<BoundExpression> DeferredChildren => Children;
    public override IEnumerable<BoundNode> ChildNodes
    {
        get
        {
            if (ExpressionBody != null)
                yield return ExpressionBody;
            if (StatementBody != null)
            {
                foreach (var statement in StatementBody)
                    yield return statement;
            }
        }
    }

    public BoundLambdaExpression(
        TextSpan span,
        string id,
        IReadOnlyList<VariableSymbol> parameters,
        EffectsNode? effects,
        IReadOnlyList<string> declaredEffects,
        AttributeCollection attributes,
        bool isAsync,
        bool isStatic,
        BoundExpression? expressionBody,
        IReadOnlyList<BoundStatement>? statementBody,
        string returnTypeName,
        BoundType? returnType = null,
        // v0.15 E2 slice b, §5 — the lambda's DECLARED row (ρ_decl), computed
        // by the binder from `effects`. Omitted (or `null`) means Unknown, NOT
        // pure: §3.5 infers an omitted lambda row from the body, and the body's
        // row is E3's to compute.
        EffectRow? declaredRow = null,
        IReadOnlySet<VariableSymbol>? deferredMutations = null)
        : base(span)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        Effects = effects;
        DeclaredEffects = declaredEffects ?? Array.Empty<string>();
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
        IsAsync = isAsync;
        IsStatic = isStatic;
        ExpressionBody = expressionBody;
        StatementBody = statementBody;
        DeferredMutations = deferredMutations
            ?? new HashSet<VariableSymbol>(ReferenceEqualityComparer.Instance);
        ReturnTypeName = returnTypeName ?? throw new ArgumentNullException(nameof(returnTypeName));
        // v0.15 E1 slice 2b — a lambda's type is a FUNCTION type, not a nominal
        // one whose name happens to spell a signature. Kind 5 is what the
        // effect pass and ExternalCallCollector test structurally, instead of
        // sniffing a "LAMBDA(" prefix off a string.
        //
        // The DisplayString is deliberately UNCHANGED (see the FunctionBoundType
        // ctor's displayOverride doc): Binder.cs:1320 infers an untyped §B's
        // TypeName from the initializer's DisplayString, so this string escapes
        // into other expressions' types, the verifier cache and the LSP
        // call-graph key. Rows (E2) decide whether to unify the spelling.
        var signature = string.Join(",", parameters.Select(parameter => parameter.TypeName));
        Type = new FunctionBoundType(
            System.Collections.Immutable.ImmutableArray.CreateRange(
                parameters.Select(
                    parameter => (BoundType)new NominalBoundType(parameter.TypeName))),
            // The body's own bound type when the binder has one (an expression
            // lambda); otherwise the string it computed for a statement body or
            // VOID, wrapped nominally. No parsing of DisplayString back into a
            // BoundType — the caller hands over the real type or nothing.
            returnType ?? new NominalBoundType(returnTypeName),
            displayOverride:
                $"{(isAsync ? "ASYNC_" : "")}LAMBDA({signature})->{returnTypeName}",
            // v0.15 E2 slice b, §8.2 — the row rides on the TYPE, which is what
            // makes two lambdas with the same shape and different declared
            // effects different types.
            row: declaredRow);
        Children = expressionBody != null ? [expressionBody] : Array.Empty<BoundExpression>();
    }
}

public sealed class BoundQuantifierExpression : BoundExpression
{
    public string NodeTypeName { get; }
    public IReadOnlyList<VariableSymbol> BoundVariables { get; }
    public BoundExpression Body { get; }
    public override BoundType Type { get; } = new NominalBoundType("BOOL");
    public override IReadOnlyList<BoundExpression> Children { get; }
    public override IReadOnlyList<BoundExpression> DeferredChildren => Children;

    public BoundQuantifierExpression(
        TextSpan span,
        string nodeTypeName,
        IReadOnlyList<VariableSymbol> boundVariables,
        BoundExpression body)
        : base(span)
    {
        NodeTypeName = nodeTypeName ?? throw new ArgumentNullException(nameof(nodeTypeName));
        BoundVariables = boundVariables ?? throw new ArgumentNullException(nameof(boundVariables));
        Body = body ?? throw new ArgumentNullException(nameof(body));
        Children = [body];
    }
}

public sealed class BoundMatchExpression : BoundExpression
{
    public string Id { get; }
    public BoundExpression Target { get; }
    public IReadOnlyList<BoundMatchCase> Cases { get; }
    public AttributeCollection Attributes { get; }
    public override BoundType Type { get; }
    public override IReadOnlyList<BoundExpression> Children { get; }
    public override IReadOnlyList<BoundExpression> DeferredChildren { get; }
    public override IEnumerable<BoundNode> ChildNodes => [Target, .. Cases];

    public BoundMatchExpression(
        TextSpan span,
        string id,
        BoundExpression target,
        IReadOnlyList<BoundMatchCase> cases,
        AttributeCollection attributes,
        string resultType)
        : base(span)
    {
        Id = id ?? "";
        Target = target ?? throw new ArgumentNullException(nameof(target));
        Cases = cases ?? throw new ArgumentNullException(nameof(cases));
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
        if (resultType is null) throw new ArgumentNullException(nameof(resultType));
        var shape = NullabilityResultTypes.Join(
            cases.Where(matchCase => matchCase.Result != null).Select(matchCase => matchCase.Result!));
        Type = shape ?? ExpressionResultTypes.Join(resultType,
            cases.Where(matchCase => matchCase.Result != null).Select(matchCase => matchCase.Result!));
        HasUnknownInferredType = cases.Any(matchCase => matchCase.Result?.HasUnknownInferredType == true);
        MethodInputArrayType = shape as ArrayBoundType;
        GenericNullabilityType = shape as GenericInstantiationBoundType;
        Children =
        [
            target,
            .. cases.Where(matchCase => matchCase.Guard != null).Select(matchCase => matchCase.Guard!),
            .. cases.Where(matchCase => matchCase.Result != null).Select(matchCase => matchCase.Result!)
        ];
        DeferredChildren =
        [
            .. cases.Where(matchCase => matchCase.Guard != null).Select(matchCase => matchCase.Guard!),
            .. cases.Where(matchCase => matchCase.Result != null).Select(matchCase => matchCase.Result!)
        ];
    }
}
