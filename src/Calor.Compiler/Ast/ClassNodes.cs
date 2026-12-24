using Calor.Compiler.Parsing;

namespace Calor.Compiler.Ast;

/// <summary>
/// Method modifiers for OOP.
/// </summary>
[Flags]
public enum MethodModifiers
{
    None = 0,
    Virtual = 1,
    Override = 2,
    Abstract = 4,
    Sealed = 8,
    Static = 16,
    Const = 32,
    Readonly = 64,
    Required = 128,
    Partial = 256,
    Extern = 512,
    Unsafe = 1024,
    Volatile = 2048
}

/// <summary>
/// Represents an interface definition.
/// §IFACE{i001:IShape}&lt;T&gt;
///   §METHOD{m001:Area} §O{f64} §/METHOD{m001}
/// §/IFACE{i001}
/// </summary>
public sealed class InterfaceDefinitionNode : TypeDefinitionNode
{
    public Visibility Visibility { get; }

    /// <summary>
    /// Interface methods (signatures only).
    /// </summary>
    public IReadOnlyList<MethodSignatureNode> Methods { get; }

    /// <summary>
    /// Interface properties.
    /// </summary>
    public IReadOnlyList<PropertyNode> Properties { get; }

    /// <summary>
    /// Interface indexers.
    /// </summary>
    public IReadOnlyList<IndexerNode> Indexers { get; }

    /// <summary>
    /// Interfaces this interface extends.
    /// </summary>
    public IReadOnlyList<string> BaseInterfaces { get; }
    public IReadOnlyList<TextSpan> BaseInterfaceSpans { get; }

    /// <summary>
    /// Type parameters if this is a generic interface.
    /// </summary>
    public IReadOnlyList<TypeParameterNode> TypeParameters { get; }

    /// <summary>
    /// C#-style attributes (e.g., [@Obsolete], [@ComVisible]).
    /// </summary>
    public IReadOnlyList<CalorAttributeNode> CSharpAttributes { get; }
    public IReadOnlyList<CSharpInteropBlockNode> InteropBlocks { get; }
    public IReadOnlyList<MemberPreprocessorBlockNode> PreprocessorBlocks { get; }
    public IReadOnlyList<AstNode> Items { get; }

    public InterfaceDefinitionNode(
        TextSpan span,
        string id,
        string name,
        IReadOnlyList<string> baseInterfaces,
        IReadOnlyList<MethodSignatureNode> methods,
        AttributeCollection attributes)
        : this(span, id, name, baseInterfaces, Array.Empty<TypeParameterNode>(), methods, Array.Empty<PropertyNode>(), attributes, Array.Empty<CalorAttributeNode>())
    {
    }

    public InterfaceDefinitionNode(
        TextSpan span,
        string id,
        string name,
        IReadOnlyList<string> baseInterfaces,
        IReadOnlyList<MethodSignatureNode> methods,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes)
        : this(span, id, name, baseInterfaces, Array.Empty<TypeParameterNode>(), methods, Array.Empty<PropertyNode>(), attributes, csharpAttributes)
    {
    }

    public InterfaceDefinitionNode(
        TextSpan span,
        string id,
        string name,
        IReadOnlyList<string> baseInterfaces,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<MethodSignatureNode> methods,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes)
        : this(span, id, name, baseInterfaces, typeParameters, methods, Array.Empty<PropertyNode>(), attributes, csharpAttributes)
    {
    }

    public InterfaceDefinitionNode(
        TextSpan span,
        string id,
        string name,
        IReadOnlyList<string> baseInterfaces,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<MethodSignatureNode> methods,
        IReadOnlyList<PropertyNode> properties,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes)
        : this(span, id, name, baseInterfaces, typeParameters, methods, properties, attributes, csharpAttributes, indexers: null)
    {
    }

    public InterfaceDefinitionNode(
        TextSpan span,
        string id,
        string name,
        IReadOnlyList<string> baseInterfaces,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<MethodSignatureNode> methods,
        IReadOnlyList<PropertyNode> properties,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes,
        IReadOnlyList<IndexerNode>? indexers = null,
        IReadOnlyList<TextSpan>? baseInterfaceSpans = null,
        TextSpan? identifierSpan = null,
        IReadOnlyList<CSharpInteropBlockNode>? interopBlocks = null,
        IReadOnlyList<MemberPreprocessorBlockNode>? preprocessorBlocks = null,
        IReadOnlyList<AstNode>? items = null,
        Visibility visibility = Visibility.Public)
        : base(span, id, name, attributes, identifierSpan)
    {
        BaseInterfaces = baseInterfaces ?? throw new ArgumentNullException(nameof(baseInterfaces));
        BaseInterfaceSpans = baseInterfaceSpans ?? Array.Empty<TextSpan>();
        TypeParameters = typeParameters ?? throw new ArgumentNullException(nameof(typeParameters));
        Methods = methods ?? throw new ArgumentNullException(nameof(methods));
        Properties = properties ?? Array.Empty<PropertyNode>();
        Indexers = indexers ?? Array.Empty<IndexerNode>();
        CSharpAttributes = csharpAttributes ?? Array.Empty<CalorAttributeNode>();
        InteropBlocks = interopBlocks ?? Array.Empty<CSharpInteropBlockNode>();
        PreprocessorBlocks = preprocessorBlocks ?? Array.Empty<MemberPreprocessorBlockNode>();
        Items = items ?? Array.Empty<AstNode>();
        Visibility = visibility;
    }


}

/// <summary>
/// Represents a method signature (for interfaces).
/// §METHOD[m001:Area] §O[f64] §E[] §/METHOD[m001]
/// </summary>
public sealed class MethodSignatureNode : AstNode
{
    public string Id => ToolingId ?? LocalId;
    public string LocalId { get; }
    public string Name { get; }
    public TextSpan IdentifierSpan { get; init; }
    public IReadOnlyList<TypeParameterNode> TypeParameters { get; }

    /// <summary>
    /// Effect variables this interface member binds with an <c>eff</c> modifier —
    /// <c>§MT{mt001:Handle}&lt;eff e&gt;</c>. This is the member-level spelling the
    /// emitter spike chose (spike-verdict.json a3MiddlewareSpelling); an
    /// <c>eff</c> binder on the <c>§IFACE</c> itself is Calor0404 in 0.15.
    /// </summary>
    public IReadOnlyList<EffectParameterInfo> EffectParameters { get; init; }
        = Array.Empty<EffectParameterInfo>();

    public IReadOnlyList<ParameterNode> Parameters { get; }
    public OutputNode? Output { get; }
    /// <summary>
    /// The declaration's <c>§E</c> row. Settable within the compiler for ONE
    /// purpose: <see cref="Effects.EffectEnforcementPass.SynthesizeDeclaredRows"/>
    /// writes the row a generated declaration should carry (#1173), so a producer
    /// of Calor source cannot emit a body that its own row contradicts. Nothing
    /// else may rewrite a parsed declaration's row.
    /// </summary>
    public EffectsNode? Effects { get => _effects; internal set => AstMutation.Set(ref _effects, value); }
    private EffectsNode? _effects;
    public IReadOnlyList<RequiresNode> Preconditions { get; }
    public IReadOnlyList<EnsuresNode> Postconditions { get; }
    public AttributeCollection Attributes { get; }

    /// <summary>
    /// C#-style attributes (e.g., [@Obsolete]).
    /// </summary>
    public IReadOnlyList<CalorAttributeNode> CSharpAttributes { get; }

    /// <summary>
    /// True if this method signature has any contracts (preconditions or postconditions).
    /// </summary>
    public bool HasContracts => Preconditions.Count > 0 || Postconditions.Count > 0
        || Parameters.Any(parameter => parameter.InlineRefinement != null);

    public MethodSignatureNode(
        TextSpan span,
        string id,
        string name,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ParameterNode> parameters,
        OutputNode? output,
        EffectsNode? effects,
        AttributeCollection attributes)
        : this(span, id, name, typeParameters, parameters, output, effects,
               Array.Empty<RequiresNode>(), Array.Empty<EnsuresNode>(),
               attributes, Array.Empty<CalorAttributeNode>())
    {
    }

    public MethodSignatureNode(
        TextSpan span,
        string id,
        string name,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ParameterNode> parameters,
        OutputNode? output,
        EffectsNode? effects,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes)
        : this(span, id, name, typeParameters, parameters, output, effects,
               Array.Empty<RequiresNode>(), Array.Empty<EnsuresNode>(),
               attributes, csharpAttributes)
    {
    }

    public MethodSignatureNode(
        TextSpan span,
        string id,
        string name,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ParameterNode> parameters,
        OutputNode? output,
        EffectsNode? effects,
        IReadOnlyList<RequiresNode> preconditions,
        IReadOnlyList<EnsuresNode> postconditions,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes)
        : base(span)
    {
        LocalId = id ?? throw new ArgumentNullException(nameof(id));
        Name = name ?? throw new ArgumentNullException(nameof(name));
        IdentifierSpan = span;
        TypeParameters = typeParameters ?? throw new ArgumentNullException(nameof(typeParameters));
        Parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        Output = output;
        _effects = effects;
        Preconditions = preconditions ?? Array.Empty<RequiresNode>();
        Postconditions = postconditions ?? Array.Empty<EnsuresNode>();
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
        CSharpAttributes = csharpAttributes ?? Array.Empty<CalorAttributeNode>();
    }


}

/// <summary>
/// Represents a class definition.
/// §CLASS[c001:Shape:abs]
///   §IMPL[IShape]
///   §FIELD[string:Name:pri]
///   §METHOD[m001:Area:pub:abs] §O[f64] §E[] §/METHOD[m001]
/// §/CLASS[c001]
/// </summary>
public sealed class ClassDefinitionNode : TypeDefinitionNode
{
    /// <summary>
    /// True if this is an abstract class.
    /// </summary>
    public bool IsAbstract { get; }

    /// <summary>
    /// True if this is a sealed class.
    /// </summary>
    public bool IsSealed { get; }

    /// <summary>
    /// True if this is a partial class.
    /// </summary>
    public bool IsPartial { get; }

    /// <summary>
    /// True if this is a static class.
    /// </summary>
    public bool IsStatic { get; }

    /// <summary>
    /// A named module uses the shared type-member representation, but owns
    /// static functions rather than instance methods. C# lowers it to a static class.
    /// </summary>
    public bool IsModule { get; }

    /// <summary>
    /// 0.30: the row of the type's implicit static initialization, written as a header
    /// clause (<c>! codes</c> on its own line before the first member). It covers the static
    /// field and property initializers C# runs when the type has no explicit static
    /// constructor; no static constructor is synthesized, so <c>beforefieldinit</c> timing
    /// is unchanged. A type with an explicit static constructor declares the row there.
    /// Readers of the type's static fields are charged the initializers' effects and this row.
    /// </summary>
    public EffectsNode? StaticInitializerEffects { get; set => AstMutation.Set(ref field, value); }

    public bool IsRecord { get; }
    public IReadOnlyList<ParameterNode>? RecordParameters { get; }
    public IReadOnlyList<ExpressionNode>? RecordBaseArguments { get; }
    public ConstructorNode? RecordPrimaryConstructor { get; }
    public ConstructorNode? RecordCopyConstructor { get; }
    public IReadOnlyList<PropertyNode> RecordPositionalProperties { get; }

    /// <summary>
    /// True if this is a struct (value type).
    /// </summary>
    public bool IsStruct { get; }

    /// <summary>
    /// True if this is a readonly struct.
    /// </summary>
    public bool IsReadOnly { get; }

    /// <summary>
    /// The visibility level of this class (public, internal, protected, private).
    /// </summary>
    public Visibility Visibility { get; }

    /// <summary>
    /// The base class (if any).
    /// </summary>
    public string? BaseClass { get; }
    public TextSpan? BaseClassSpan { get; }

    /// <summary>
    /// Interfaces implemented by this class.
    /// </summary>
    public IReadOnlyList<string> ImplementedInterfaces { get; }
    public IReadOnlyList<TextSpan> ImplementedInterfaceSpans { get; }

    /// <summary>
    /// Type parameters if this is a generic class.
    /// </summary>
    public IReadOnlyList<TypeParameterNode> TypeParameters { get; }

    /// <summary>
    /// Fields defined in this class.
    /// </summary>
    public IReadOnlyList<ClassFieldNode> Fields { get; }

    /// <summary>
    /// Properties defined in this class.
    /// </summary>
    public IReadOnlyList<PropertyNode> Properties { get; }

    /// <summary>
    /// Indexers defined in this class.
    /// </summary>
    public IReadOnlyList<IndexerNode> Indexers { get; }

    /// <summary>
    /// Constructors defined in this class.
    /// </summary>
    public IReadOnlyList<ConstructorNode> Constructors { get; }

    /// <summary>
    /// Methods defined in this class.
    /// </summary>
    public IReadOnlyList<MethodNode> Methods { get; }

    /// <summary>
    /// Events defined in this class.
    /// </summary>
    public IReadOnlyList<EventDefinitionNode> Events { get; }

    /// <summary>
    /// Operator overloads defined in this class.
    /// </summary>
    public IReadOnlyList<OperatorOverloadNode> OperatorOverloads { get; }

    /// <summary>
    /// C#-style attributes (e.g., [@Route("api/[controller]")], [@ApiController]).
    /// </summary>
    public IReadOnlyList<CalorAttributeNode> CSharpAttributes { get; }

    /// <summary>
    /// C# interop blocks (member-level raw C# preserved during partial conversion).
    /// </summary>
    public IReadOnlyList<CSharpInteropBlockNode> InteropBlocks { get; }

    /// <summary>
    /// Preprocessor conditional blocks wrapping class members (#if/#elif/#else/#endif).
    /// </summary>
    public IReadOnlyList<MemberPreprocessorBlockNode> PreprocessorBlocks { get; }

    /// <summary>
    /// Source file path for partial class tracking (set during project-level migration).
    /// </summary>
    public string? SourceFile { get; set => AstMutation.Set(ref field, value); }

    /// <summary>
    /// Nested class/struct/record declarations inside this type.
    /// </summary>
    public IReadOnlyList<ClassDefinitionNode> NestedClasses { get; }

    /// <summary>
    /// Nested interface declarations inside this type.
    /// </summary>
    public IReadOnlyList<InterfaceDefinitionNode> NestedInterfaces { get; }

    /// <summary>
    /// Nested enum declarations inside this type.
    /// </summary>
    public IReadOnlyList<EnumDefinitionNode> NestedEnums { get; }

    /// <summary>
    /// Nested delegate declarations inside this type.
    /// </summary>
    public IReadOnlyList<DelegateDefinitionNode> NestedDelegates { get; }

    /// <summary>Source-ordered members used when compiler directives retain lexical placement.</summary>
    public IReadOnlyList<AstNode> Items { get; }

    public ClassDefinitionNode(
        TextSpan span,
        string id,
        string name,
        bool isAbstract,
        bool isSealed,
        string? baseClass,
        IReadOnlyList<string> implementedInterfaces,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ClassFieldNode> fields,
        IReadOnlyList<MethodNode> methods,
        AttributeCollection attributes)
        : this(span, id, name, isAbstract, isSealed, isPartial: false, isStatic: false, baseClass, implementedInterfaces,
               typeParameters, fields, Array.Empty<PropertyNode>(), Array.Empty<ConstructorNode>(), methods,
               Array.Empty<EventDefinitionNode>(), Array.Empty<OperatorOverloadNode>(), attributes, Array.Empty<CalorAttributeNode>())
    {
    }

    public ClassDefinitionNode(
        TextSpan span,
        string id,
        string name,
        bool isAbstract,
        bool isSealed,
        string? baseClass,
        IReadOnlyList<string> implementedInterfaces,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ClassFieldNode> fields,
        IReadOnlyList<PropertyNode> properties,
        IReadOnlyList<ConstructorNode> constructors,
        IReadOnlyList<MethodNode> methods,
        AttributeCollection attributes)
        : this(span, id, name, isAbstract, isSealed, isPartial: false, isStatic: false, baseClass, implementedInterfaces,
               typeParameters, fields, properties, constructors, methods,
               Array.Empty<EventDefinitionNode>(), Array.Empty<OperatorOverloadNode>(), attributes, Array.Empty<CalorAttributeNode>())
    {
    }

    public ClassDefinitionNode(
        TextSpan span,
        string id,
        string name,
        bool isAbstract,
        bool isSealed,
        string? baseClass,
        IReadOnlyList<string> implementedInterfaces,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ClassFieldNode> fields,
        IReadOnlyList<PropertyNode> properties,
        IReadOnlyList<ConstructorNode> constructors,
        IReadOnlyList<MethodNode> methods,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes)
        : this(span, id, name, isAbstract, isSealed, isPartial: false, isStatic: false, baseClass, implementedInterfaces,
               typeParameters, fields, properties, constructors, methods,
               Array.Empty<EventDefinitionNode>(), Array.Empty<OperatorOverloadNode>(), attributes, csharpAttributes)
    {
    }

    public ClassDefinitionNode(
        TextSpan span,
        string id,
        string name,
        bool isAbstract,
        bool isSealed,
        bool isPartial,
        bool isStatic,
        string? baseClass,
        IReadOnlyList<string> implementedInterfaces,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ClassFieldNode> fields,
        IReadOnlyList<PropertyNode> properties,
        IReadOnlyList<ConstructorNode> constructors,
        IReadOnlyList<MethodNode> methods,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes)
        : this(span, id, name, isAbstract, isSealed, isPartial, isStatic, baseClass, implementedInterfaces,
               typeParameters, fields, properties, constructors, methods,
               Array.Empty<EventDefinitionNode>(), Array.Empty<OperatorOverloadNode>(), attributes, csharpAttributes)
    {
    }

    public ClassDefinitionNode(
        TextSpan span,
        string id,
        string name,
        bool isAbstract,
        bool isSealed,
        bool isPartial,
        bool isStatic,
        string? baseClass,
        IReadOnlyList<string> implementedInterfaces,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ClassFieldNode> fields,
        IReadOnlyList<PropertyNode> properties,
        IReadOnlyList<ConstructorNode> constructors,
        IReadOnlyList<MethodNode> methods,
        IReadOnlyList<EventDefinitionNode> events,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes)
        : this(span, id, name, isAbstract, isSealed, isPartial, isStatic, baseClass, implementedInterfaces,
               typeParameters, fields, properties, constructors, methods,
               events, Array.Empty<OperatorOverloadNode>(), attributes, csharpAttributes)
    {
    }

    public ClassDefinitionNode(
        TextSpan span,
        string id,
        string name,
        bool isAbstract,
        bool isSealed,
        bool isPartial,
        bool isStatic,
        string? baseClass,
        IReadOnlyList<string> implementedInterfaces,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ClassFieldNode> fields,
        IReadOnlyList<PropertyNode> properties,
        IReadOnlyList<ConstructorNode> constructors,
        IReadOnlyList<MethodNode> methods,
        IReadOnlyList<EventDefinitionNode> events,
        IReadOnlyList<OperatorOverloadNode> operatorOverloads,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes,
        bool isStruct = false,
        bool isReadOnly = false,
        Visibility visibility = Visibility.Internal,
        IReadOnlyList<CSharpInteropBlockNode>? interopBlocks = null,
        IReadOnlyList<MemberPreprocessorBlockNode>? preprocessorBlocks = null,
        IReadOnlyList<ClassDefinitionNode>? nestedClasses = null,
        IReadOnlyList<InterfaceDefinitionNode>? nestedInterfaces = null,
        IReadOnlyList<EnumDefinitionNode>? nestedEnums = null,
        IReadOnlyList<IndexerNode>? indexers = null,
        IReadOnlyList<DelegateDefinitionNode>? nestedDelegates = null,
        TextSpan? identifierSpan = null,
        TextSpan? baseClassSpan = null,
        IReadOnlyList<TextSpan>? implementedInterfaceSpans = null,
        IReadOnlyList<AstNode>? items = null,
        bool isModule = false,
        bool isRecord = false,
        IReadOnlyList<ParameterNode>? recordParameters = null,
        IReadOnlyList<ExpressionNode>? recordBaseArguments = null)
        : base(span, id, name, attributes, identifierSpan)
    {
        IsAbstract = isAbstract;
        IsSealed = isSealed;
        IsPartial = isPartial;
        IsModule = isModule;
        IsRecord = isRecord;
        RecordParameters = recordParameters;
        RecordBaseArguments = recordBaseArguments;
        if (isRecord && (isStatic || isModule || (isReadOnly && !isStruct)))
            throw new ArgumentException("Records cannot be static; only record structs can be readonly.");
        if (!isRecord && (recordParameters != null || recordBaseArguments != null))
            throw new ArgumentException("Positional record metadata requires a record declaration.");
        IsStatic = isStatic || isModule;
        IsStruct = isStruct;
        IsReadOnly = isReadOnly;
        Visibility = visibility;
        BaseClass = baseClass;
        BaseClassSpan = baseClassSpan;
        ImplementedInterfaces = implementedInterfaces ?? throw new ArgumentNullException(nameof(implementedInterfaces));
        ImplementedInterfaceSpans = implementedInterfaceSpans ?? Array.Empty<TextSpan>();
        TypeParameters = typeParameters ?? throw new ArgumentNullException(nameof(typeParameters));
        Fields = fields ?? throw new ArgumentNullException(nameof(fields));
        Properties = properties ?? throw new ArgumentNullException(nameof(properties));
        Indexers = indexers ?? Array.Empty<IndexerNode>();
        Constructors = constructors ?? throw new ArgumentNullException(nameof(constructors));
        Methods = methods ?? throw new ArgumentNullException(nameof(methods));
        Events = events ?? Array.Empty<EventDefinitionNode>();
        OperatorOverloads = operatorOverloads ?? Array.Empty<OperatorOverloadNode>();
        CSharpAttributes = csharpAttributes ?? Array.Empty<CalorAttributeNode>();
        InteropBlocks = interopBlocks ?? Array.Empty<CSharpInteropBlockNode>();
        PreprocessorBlocks = preprocessorBlocks ?? Array.Empty<MemberPreprocessorBlockNode>();
        NestedClasses = nestedClasses ?? Array.Empty<ClassDefinitionNode>();
        NestedInterfaces = nestedInterfaces ?? Array.Empty<InterfaceDefinitionNode>();
        NestedEnums = nestedEnums ?? Array.Empty<EnumDefinitionNode>();
        NestedDelegates = nestedDelegates ?? Array.Empty<DelegateDefinitionNode>();
        Items = items ?? Array.Empty<AstNode>();
        RecordPositionalProperties = Array.Empty<PropertyNode>();
        var recordSelfType = typeParameters.Count == 0 ? name
            : $"{name}<{string.Join(",", typeParameters.Select(parameter => parameter.Name))}>";
        bool IsCopyConstructor(ConstructorNode constructor) => !isStruct && !constructor.IsStatic
            && constructor.Parameters.Count == 1 && constructor.Parameters[0].TypeName == recordSelfType;
        if (recordParameters != null || isRecord && constructors.All(constructor => constructor.IsStatic || IsCopyConstructor(constructor)))
        {
            var primaryParameters = recordParameters ?? [];
            var mutable = isStruct && !isReadOnly;
            // Synthesized declarations participate in binding and effect inference,
            // but emission leaves their implementation to the C# record compiler.
            RecordPositionalProperties = primaryParameters
                .Where(parameter => !properties.Any(property => property.Name == parameter.Name)
                    && !fields.Any(field => field.Name == parameter.Name))
                .Select(parameter => new PropertyNode(
                    parameter.Span, $"{id}:positional:{parameter.Name}", parameter.Name,
                    parameter.TypeName, Visibility.Public, MethodModifiers.None,
                    new PropertyAccessorNode(parameter.Span, PropertyAccessorNode.AccessorKind.Get,
                        null, [], [], new AttributeCollection()),
                    mutable ? new PropertyAccessorNode(parameter.Span, PropertyAccessorNode.AccessorKind.Set,
                        null, [], [], new AttributeCollection()) : null,
                    mutable ? null : new PropertyAccessorNode(parameter.Span, PropertyAccessorNode.AccessorKind.Init,
                        null, [], [], new AttributeCollection()),
                    null, new AttributeCollection(), [],
                    identifierSpan: parameter.IdentifierSpan,
                    typeNameSpan: parameter.TypeNameSpan, row: parameter.Row))
                .ToArray();
            Properties = properties.Concat(RecordPositionalProperties).ToArray();
            RecordPrimaryConstructor = new ConstructorNode(
                new TextSpan(span.Start, 0, span.Line, span.Column),
                $"{id}:primary", isAbstract ? Visibility.Protected : Visibility.Public,
                primaryParameters, [],
                recordBaseArguments == null ? null : new ConstructorInitializerNode(span, true, recordBaseArguments),
                RecordPositionalProperties.Select(property => (StatementNode)new AssignmentStatementNode(
                    property.Span,
                    new FieldAccessNode(property.Span, new ThisExpressionNode(property.Span), property.Name),
                    new ReferenceNode(property.Span, property.Name, isVerbatim: true))).ToArray(),
                new AttributeCollection());
            Constructors = constructors.Append(RecordPrimaryConstructor).ToArray();
        }
        if (isRecord && !isStruct && !constructors.Any(IsCopyConstructor))
        {
            var copySpan = IdentifierSpan;
            var original = new ParameterNode(copySpan, "original", recordSelfType, new AttributeCollection());
            RecordCopyConstructor = new ConstructorNode(copySpan, $"{id}:copy",
                isSealed ? Visibility.Private : Visibility.Protected, [original], [],
                baseClass == null ? null : new ConstructorInitializerNode(copySpan, true,
                    [new ReferenceNode(copySpan, original.Name, isVerbatim: true)]),
                [], new AttributeCollection());
            Constructors = Constructors.Append(RecordCopyConstructor).ToArray();
        }
    }


}

/// <summary>
/// Represents a field in a class.
/// §FLD[string:Name:pri]
/// </summary>
public sealed class ClassFieldNode : AstNode
{
    public string Name { get; }
    public TextSpan IdentifierSpan { get; }
    public string TypeName { get; }
    public TextSpan TypeNameSpan { get; }
    public Visibility Visibility { get; }
    public MethodModifiers Modifiers { get; }
    public bool IsStatic => Modifiers.HasFlag(MethodModifiers.Static);
    public bool IsRequired => Modifiers.HasFlag(MethodModifiers.Required);
    public bool IsVolatile => Modifiers.HasFlag(MethodModifiers.Volatile);
    public ExpressionNode? DefaultValue { get; }
    public AttributeCollection Attributes { get; }

    /// <summary>
    /// C#-style attributes (e.g., [@JsonIgnore], [@NonSerialized]).
    /// </summary>
    public IReadOnlyList<CalorAttributeNode> CSharpAttributes { get; }

    /// <summary>
    /// Optional effect row annotating the field type, written same-line-adjacent to
    /// the header group: <c>§FLD{Action&lt;i32&gt;:onChange:priv} §E{cw}</c>.
    /// Position 8 of docs/design/effect-rows-in-the-type-system.md §3.3. A <c>§E</c>
    /// on a later line is Calor0405 — the class-member loop has no <c>§E</c> arm.
    /// </summary>
    public EffectsNode? Row { get; }

    public ClassFieldNode(
        TextSpan span,
        string name,
        string typeName,
        Visibility visibility,
        ExpressionNode? defaultValue,
        AttributeCollection attributes)
        : this(span, name, typeName, visibility, MethodModifiers.None, defaultValue, attributes, Array.Empty<CalorAttributeNode>())
    {
    }

    public ClassFieldNode(
        TextSpan span,
        string name,
        string typeName,
        Visibility visibility,
        ExpressionNode? defaultValue,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes)
        : this(span, name, typeName, visibility, MethodModifiers.None, defaultValue, attributes, csharpAttributes)
    {
    }

    public ClassFieldNode(
        TextSpan span,
        string name,
        string typeName,
        Visibility visibility,
        MethodModifiers modifiers,
        ExpressionNode? defaultValue,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes,
        TextSpan? identifierSpan = null,
        TextSpan? typeNameSpan = null,
        EffectsNode? row = null)
        : base(span)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        IdentifierSpan = identifierSpan ?? span;
        TypeName = typeName ?? throw new ArgumentNullException(nameof(typeName));
        TypeNameSpan = typeNameSpan ?? TextSpan.Empty;
        Visibility = visibility;
        Modifiers = modifiers;
        DefaultValue = defaultValue;
        Row = row;
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
        CSharpAttributes = csharpAttributes ?? Array.Empty<CalorAttributeNode>();
    }


}

/// <summary>
/// Represents a method in a class (like FunctionNode but with OOP modifiers).
/// §METHOD[m001:Area:pub:over]
///   §O[f64] §E[]
///   §R §OP[kind=mul] 3.14159 §OP[kind=mul] §REF[name=Radius] §REF[name=Radius]
/// §/METHOD[m001]
/// </summary>
public sealed class MethodNode : AstNode
{
    public string Id => ToolingId ?? LocalId;
    public string LocalId { get; }
    public string Name { get; }
    public TextSpan IdentifierSpan { get; }
    public Visibility Visibility { get; }
    public MethodModifiers Modifiers { get; }
    public IReadOnlyList<TypeParameterNode> TypeParameters { get; }
    private IReadOnlyList<EffectParameterInfo> _effectParameters = Array.Empty<EffectParameterInfo>();

    /// <summary>
    /// Effect variables this method binds with an <c>eff</c> modifier in its
    /// type-parameter list — <c>§MT{mt001:Handle:pub}&lt;eff e&gt;</c>. Kept out of
    /// <see cref="TypeParameters"/> so codegen erases them by construction.
    /// </summary>
    public IReadOnlyList<EffectParameterInfo> EffectParameters
    {
        get => _effectParameters;
        init => _effectParameters = value;
    }

    internal void SetSynthesizedEffectParameters(IReadOnlyList<EffectParameterInfo> parameters)
        => AstMutation.Set(ref _effectParameters, parameters);

    public IReadOnlyList<ParameterNode> Parameters { get; }
    public OutputNode? Output { get; }
    /// <summary>
    /// The declaration's <c>§E</c> row. Settable within the compiler for ONE
    /// purpose: <see cref="Effects.EffectEnforcementPass.SynthesizeDeclaredRows"/>
    /// writes the row a generated declaration should carry (#1173), so a producer
    /// of Calor source cannot emit a body that its own row contradicts. Nothing
    /// else may rewrite a parsed declaration's row.
    /// </summary>
    public EffectsNode? Effects { get => _effects; internal set => AstMutation.Set(ref _effects, value); }
    private EffectsNode? _effects;
    public IReadOnlyList<RequiresNode> Preconditions { get; }
    public IReadOnlyList<EnsuresNode> Postconditions { get; }
    public IReadOnlyList<StatementNode> Body { get; }
    public AttributeCollection Attributes { get; }

    /// <summary>
    /// C#-style attributes (e.g., [@HttpPost], [@Authorize], [@Route("api/users")]).
    /// </summary>
    public IReadOnlyList<CalorAttributeNode> CSharpAttributes { get; }

    /// <summary>
    /// True if this is an async method.
    /// </summary>
    public bool IsAsync { get; }
    public SinceNode? Since { get; }
    public DeprecatedNode? Deprecated { get; }
    public IReadOnlyList<BreakingChangeNode> BreakingChanges { get; }

    public MethodNode(
        TextSpan span,
        string id,
        string name,
        Visibility visibility,
        MethodModifiers modifiers,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ParameterNode> parameters,
        OutputNode? output,
        EffectsNode? effects,
        IReadOnlyList<RequiresNode> preconditions,
        IReadOnlyList<EnsuresNode> postconditions,
        IReadOnlyList<StatementNode> body,
        AttributeCollection attributes)
        : this(span, id, name, visibility, modifiers, typeParameters, parameters, output, effects,
               preconditions, postconditions, body, attributes, Array.Empty<CalorAttributeNode>(), false)
    {
    }

    public MethodNode(
        TextSpan span,
        string id,
        string name,
        Visibility visibility,
        MethodModifiers modifiers,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<ParameterNode> parameters,
        OutputNode? output,
        EffectsNode? effects,
        IReadOnlyList<RequiresNode> preconditions,
        IReadOnlyList<EnsuresNode> postconditions,
        IReadOnlyList<StatementNode> body,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes,
        bool isAsync = false,
        TextSpan? identifierSpan = null,
        SinceNode? since = null,
        DeprecatedNode? deprecated = null,
        IReadOnlyList<BreakingChangeNode>? breakingChanges = null)
        : base(span)
    {
        LocalId = id ?? throw new ArgumentNullException(nameof(id));
        Name = name ?? throw new ArgumentNullException(nameof(name));
        IdentifierSpan = identifierSpan ?? span;
        Visibility = visibility;
        Modifiers = modifiers;
        TypeParameters = typeParameters ?? throw new ArgumentNullException(nameof(typeParameters));
        Parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        Output = output;
        _effects = effects;
        Preconditions = preconditions ?? throw new ArgumentNullException(nameof(preconditions));
        Postconditions = postconditions ?? throw new ArgumentNullException(nameof(postconditions));
        Body = body ?? throw new ArgumentNullException(nameof(body));
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
        CSharpAttributes = csharpAttributes ?? Array.Empty<CalorAttributeNode>();
        IsAsync = isAsync;
        Since = since;
        Deprecated = deprecated;
        BreakingChanges = breakingChanges ?? Array.Empty<BreakingChangeNode>();
    }

    public bool IsVirtual => (Modifiers & MethodModifiers.Virtual) != 0;
    public bool IsOverride => (Modifiers & MethodModifiers.Override) != 0;
    public bool IsAbstract => (Modifiers & MethodModifiers.Abstract) != 0;
    public bool IsSealed => (Modifiers & MethodModifiers.Sealed) != 0;
    public bool IsStatic => (Modifiers & MethodModifiers.Static) != 0;
    public bool IsPartial => (Modifiers & MethodModifiers.Partial) != 0;
    public bool IsExtern => (Modifiers & MethodModifiers.Extern) != 0;
    public bool IsUnsafe => (Modifiers & MethodModifiers.Unsafe) != 0;
    public bool HasContracts => Preconditions.Count > 0 || Postconditions.Count > 0
        || Parameters.Any(parameter => parameter.InlineRefinement != null);


}

/// <summary>
/// The kind of operator overload.
/// </summary>
public enum OperatorOverloadKind
{
    // Binary operators
    Add,
    Subtract,
    Multiply,
    Divide,
    Modulo,
    Equality,
    Inequality,
    LessThan,
    GreaterThan,
    LessThanOrEqual,
    GreaterThanOrEqual,
    BitwiseAnd,
    BitwiseOr,
    BitwiseXor,
    LeftShift,
    RightShift,
    // Unary operators
    UnaryPlus,
    UnaryNegate,
    LogicalNot,
    BitwiseNot,
    Increment,
    Decrement,
    True,
    False,
    // Conversion operators
    Implicit,
    Explicit
}

/// <summary>
/// Represents an operator overload declaration.
/// §OP{id:operator:visibility}
///   §I{MyType:left}
///   §I{MyType:right}
///   §O{MyType}
///   §Q (>= (. left Value) 0)
///   §S (>= (. result Value) 0)
///   §R §NEW{MyType}((+ (. left Value) (. right Value)))§/NEW
/// §/OP{id}
/// </summary>
public sealed class OperatorOverloadNode : AstNode
{
    public string Id => ToolingId ?? LocalId;
    public string LocalId { get; }
    public string OperatorToken { get; }
    public OperatorOverloadKind Kind { get; }
    public Visibility Visibility { get; }
    public IReadOnlyList<ParameterNode> Parameters { get; }
    public OutputNode? Output { get; }
    public IReadOnlyList<RequiresNode> Preconditions { get; }
    public IReadOnlyList<EnsuresNode> Postconditions { get; }
    public IReadOnlyList<StatementNode> Body { get; }
    public AttributeCollection Attributes { get; }
    public IReadOnlyList<CalorAttributeNode> CSharpAttributes { get; }

    public bool IsConversion => Kind == OperatorOverloadKind.Implicit || Kind == OperatorOverloadKind.Explicit;
    public EffectsNode? Effects { get; set => AstMutation.Set(ref field, value); }
    public bool IsUnary => Kind is OperatorOverloadKind.UnaryPlus or OperatorOverloadKind.UnaryNegate
        or OperatorOverloadKind.LogicalNot or OperatorOverloadKind.BitwiseNot
        or OperatorOverloadKind.Increment or OperatorOverloadKind.Decrement
        or OperatorOverloadKind.True or OperatorOverloadKind.False;
    public bool IsBinary => !IsConversion && !IsUnary;

    public OperatorOverloadNode(
        TextSpan span,
        string id,
        string operatorToken,
        OperatorOverloadKind kind,
        Visibility visibility,
        IReadOnlyList<ParameterNode> parameters,
        OutputNode? output,
        IReadOnlyList<RequiresNode> preconditions,
        IReadOnlyList<EnsuresNode> postconditions,
        IReadOnlyList<StatementNode> body,
        AttributeCollection attributes)
        : this(span, id, operatorToken, kind, visibility, parameters, output, preconditions, postconditions, body, attributes, Array.Empty<CalorAttributeNode>())
    {
    }

    public OperatorOverloadNode(
        TextSpan span,
        string id,
        string operatorToken,
        OperatorOverloadKind kind,
        Visibility visibility,
        IReadOnlyList<ParameterNode> parameters,
        OutputNode? output,
        IReadOnlyList<RequiresNode> preconditions,
        IReadOnlyList<EnsuresNode> postconditions,
        IReadOnlyList<StatementNode> body,
        AttributeCollection attributes,
        IReadOnlyList<CalorAttributeNode> csharpAttributes)
        : base(span)
    {
        LocalId = id ?? throw new ArgumentNullException(nameof(id));
        OperatorToken = operatorToken ?? throw new ArgumentNullException(nameof(operatorToken));
        Kind = kind;
        Visibility = visibility;
        Parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        Output = output;
        Preconditions = preconditions ?? Array.Empty<RequiresNode>();
        Postconditions = postconditions ?? Array.Empty<EnsuresNode>();
        Body = body ?? throw new ArgumentNullException(nameof(body));
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
        CSharpAttributes = csharpAttributes ?? Array.Empty<CalorAttributeNode>();
    }

    /// <summary>
    /// Resolves the operator kind from a token string and parameter count.
    /// Ambiguous operators like + and - are resolved based on parameter count.
    /// </summary>
    public static OperatorOverloadKind ResolveOperatorKind(string token, int paramCount)
    {
        return token switch
        {
            "+" when paramCount == 1 => OperatorOverloadKind.UnaryPlus,
            "+" => OperatorOverloadKind.Add,
            "-" when paramCount == 1 => OperatorOverloadKind.UnaryNegate,
            "-" => OperatorOverloadKind.Subtract,
            "*" => OperatorOverloadKind.Multiply,
            "/" => OperatorOverloadKind.Divide,
            "%" => OperatorOverloadKind.Modulo,
            "==" => OperatorOverloadKind.Equality,
            "!=" => OperatorOverloadKind.Inequality,
            "<" => OperatorOverloadKind.LessThan,
            ">" => OperatorOverloadKind.GreaterThan,
            "<=" => OperatorOverloadKind.LessThanOrEqual,
            ">=" => OperatorOverloadKind.GreaterThanOrEqual,
            "&" => OperatorOverloadKind.BitwiseAnd,
            "|" => OperatorOverloadKind.BitwiseOr,
            "^" => OperatorOverloadKind.BitwiseXor,
            "<<" => OperatorOverloadKind.LeftShift,
            ">>" => OperatorOverloadKind.RightShift,
            "!" => OperatorOverloadKind.LogicalNot,
            "~" => OperatorOverloadKind.BitwiseNot,
            "++" => OperatorOverloadKind.Increment,
            "--" => OperatorOverloadKind.Decrement,
            "true" => OperatorOverloadKind.True,
            "false" => OperatorOverloadKind.False,
            "implicit" => OperatorOverloadKind.Implicit,
            "explicit" => OperatorOverloadKind.Explicit,
            _ => throw new ArgumentException($"Unknown operator token: {token}", nameof(token))
        };
    }


}

/// <summary>
/// Represents a 'new' expression.
/// §NEW[Circle] §A "MyCircle" §A 5.0 §/NEW
/// Or with object initializer: §NEW[Person] { Name: "John", Age: 30 }
/// </summary>
public sealed class NewExpressionNode : ExpressionNode
{
    public string TypeName { get; }
    public TextSpan TypeNameSpan { get; }
    public TypeReferenceNode TypeReference { get; }
    public IReadOnlyList<string> TypeArguments { get; }
    public IReadOnlyList<ExpressionNode> Arguments { get; }
    public IReadOnlyList<string?>? ArgumentNames { get; }

    /// <summary>
    /// Object initializer property assignments (e.g., new Person { Name = "John", Age = 30 }).
    /// </summary>
    public IReadOnlyList<ObjectInitializerAssignment> Initializers { get; }
    public IReadOnlyList<CallExpressionNode> CollectionInitializers { get; }

    public NewExpressionNode(
        TextSpan span,
        string typeName,
        IReadOnlyList<string> typeArguments,
        IReadOnlyList<ExpressionNode> arguments)
        : this(span, typeName, typeArguments, arguments, Array.Empty<ObjectInitializerAssignment>())
    {
    }

    public NewExpressionNode(
        TextSpan span,
        string typeName,
        IReadOnlyList<string> typeArguments,
        IReadOnlyList<ExpressionNode> arguments,
        IReadOnlyList<ObjectInitializerAssignment> initializers,
        TextSpan? typeNameSpan = null,
        TypeReferenceNode? typeReference = null,
        IReadOnlyList<string?>? argumentNames = null,
        IReadOnlyList<CallExpressionNode>? collectionInitializers = null)
        : base(span)
    {
        TypeName = typeName ?? throw new ArgumentNullException(nameof(typeName));
        TypeNameSpan = typeNameSpan ?? span;
        TypeArguments = typeArguments ?? throw new ArgumentNullException(nameof(typeArguments));
        TypeReference = typeReference ?? new TypeReferenceNode(
            TypeNameSpan,
            TypeName,
            TypeArguments
                .Select(argument => new TypeReferenceNode(TextSpan.Empty, argument))
                .ToArray());
        Arguments = arguments ?? throw new ArgumentNullException(nameof(arguments));
        if (argumentNames != null && argumentNames.Count != Arguments.Count)
            throw new ArgumentException("Argument names must align with constructor arguments.", nameof(argumentNames));
        ArgumentNames = argumentNames;
        Initializers = initializers ?? Array.Empty<ObjectInitializerAssignment>();
        CollectionInitializers = collectionInitializers ?? Array.Empty<CallExpressionNode>();
        if (Initializers.Count > 0 && CollectionInitializers.Count > 0)
            throw new ArgumentException("Object and collection initializer entries cannot be mixed.", nameof(collectionInitializers));
    }


}

/// <summary>
/// Represents a property assignment in an object initializer.
/// </summary>
public sealed class ObjectInitializerAssignment
{
    public string PropertyName { get; }
    public ExpressionNode Value { get; }

    public ObjectInitializerAssignment(string propertyName, ExpressionNode value)
    {
        PropertyName = propertyName ?? throw new ArgumentNullException(nameof(propertyName));
        Value = value ?? throw new ArgumentNullException(nameof(value));
    }
}

/// <summary>
/// Represents an anonymous object creation expression.
/// §ANON PropertyName = value ... §/ANON
/// Emits: new { PropertyName = value, ... }
/// </summary>
public sealed class AnonymousObjectCreationNode : ExpressionNode
{
    public IReadOnlyList<ObjectInitializerAssignment> Initializers { get; }

    public AnonymousObjectCreationNode(TextSpan span, IReadOnlyList<ObjectInitializerAssignment> initializers)
        : base(span)
    {
        Initializers = initializers ?? throw new ArgumentNullException(nameof(initializers));
    }


}

/// <summary>
/// Represents a method/function call expression.
/// §C[target] §A arg1 §A arg2 §/C
/// </summary>
public sealed class CallExpressionNode : ExpressionNode
{
    public string Target { get; }
    public IReadOnlyList<ExpressionNode> Arguments { get; }
    public TextSpan CalleeSpan { get; }
    public TextSpan? ReceiverSpan { get; }

    /// <summary>
    /// Optional named argument labels, parallel to Arguments list.
    /// Null entry means positional; non-null means named (e.g., "createIfNotExists").
    /// </summary>
    public IReadOnlyList<string?>? ArgumentNames { get; }

    /// <summary>
    /// Optional argument modifiers (ref/out/in), parallel to Arguments list.
    /// Null entry means no modifier; non-null means "ref", "out", or "in".
    /// </summary>
    public IReadOnlyList<string?>? ArgumentModifiers { get; }

    /// <summary>
    /// Optional explicit generic type arguments for the method being called.
    /// E.g., for list.Cast&lt;int&gt;(), this would be ["int"].
    /// Only present when the original source had explicit type arguments.
    /// </summary>
    public IReadOnlyList<string>? TypeArguments { get; }

    public CallExpressionNode(TextSpan span, string target, IReadOnlyList<ExpressionNode> arguments)
        : this(span, target, arguments, null, null, null)
    {
    }

    public CallExpressionNode(TextSpan span, string target, IReadOnlyList<ExpressionNode> arguments, IReadOnlyList<string?>? argumentNames)
        : this(span, target, arguments, argumentNames, null, null)
    {
    }

    public CallExpressionNode(TextSpan span, string target, IReadOnlyList<ExpressionNode> arguments, IReadOnlyList<string?>? argumentNames, IReadOnlyList<string?>? argumentModifiers)
        : this(span, target, arguments, argumentNames, argumentModifiers, null)
    {
    }

    public CallExpressionNode(
        TextSpan span,
        string target,
        IReadOnlyList<ExpressionNode> arguments,
        IReadOnlyList<string?>? argumentNames,
        IReadOnlyList<string?>? argumentModifiers,
        IReadOnlyList<string>? typeArguments,
        TextSpan? calleeSpan = null,
        TextSpan? receiverSpan = null)
        : base(span)
    {
        Target = target ?? throw new ArgumentNullException(nameof(target));
        Arguments = arguments ?? throw new ArgumentNullException(nameof(arguments));
        ArgumentNames = argumentNames;
        ArgumentModifiers = argumentModifiers;
        TypeArguments = typeArguments;
        CalleeSpan = calleeSpan ?? span;
        ReceiverSpan = receiverSpan;
    }


}

/// <summary>
/// Represents a 'this' expression.
/// §THIS
/// </summary>
public sealed class ThisExpressionNode : ExpressionNode
{
    public ThisExpressionNode(TextSpan span) : base(span) { }


}

/// <summary>
/// Represents a 'base' expression for calling base class members.
/// §BASE
/// </summary>
public sealed class BaseExpressionNode : ExpressionNode
{
    public BaseExpressionNode(TextSpan span) : base(span) { }


}

/// <summary>
/// Represents a tuple literal expression.
/// (expr1, expr2, ...) → C# (expr1, expr2, ...)
/// </summary>
public sealed class TupleLiteralNode : ExpressionNode
{
    public IReadOnlyList<ExpressionNode> Elements { get; }

    public TupleLiteralNode(TextSpan span, IReadOnlyList<ExpressionNode> elements)
        : base(span)
    {
        Elements = elements ?? throw new ArgumentNullException(nameof(elements));
    }

    /// <summary>
    /// The storage locations an assignment target writes: the target itself, or every element
    /// of a (possibly nested) tuple target such as <c>set (i, (j, a[0])) ...</c>. Any scan that
    /// asks "is this written?" must go through this, not test the target node alone (#2262).
    /// </summary>
    internal static IEnumerable<ExpressionNode> AssignedLocations(ExpressionNode target)
        => target is TupleLiteralNode tuple
            ? tuple.Elements.SelectMany(AssignedLocations)
            : [target];

}
