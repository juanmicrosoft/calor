using Calor.Compiler.Ast;

namespace Calor.Compiler.TypeChecking;

/// <summary>
/// Base class for all Calor types.
/// </summary>
public abstract class CalorType : IEquatable<CalorType>
{
    /// <summary>
    /// The internal type name (e.g. <c>INT</c>, <c>STRING</c>). Used as an identity key
    /// for equality/hashing and by <see cref="PrimitiveType.FromName"/> — NOT for
    /// user-facing text. Diagnostics must use <see cref="SurfaceName"/> instead (#741).
    /// </summary>
    public abstract string Name { get; }

    /// <summary>
    /// The native surface spelling agents actually write (<c>int</c>, <c>string</c>,
    /// <c>bool</c>, <c>List&lt;string&gt;</c>, <c>string?</c>) — the form every diagnostic
    /// that echoes a type must use, so the message never teaches an un-writable internal
    /// or retired spelling (#741; 0.30 retired <c>i32</c>/<c>str</c>/<c>f64</c> and the
    /// <c>?T</c> prefix).
    /// Defaults to <see cref="Name"/> (correct for user/record/union/param types whose
    /// name is already what the user wrote); primitives and composites override to
    /// surface-spell themselves and recurse (#741).
    /// </summary>
    public virtual string SurfaceName => Name;

    public abstract bool Equals(CalorType? other);
    public override bool Equals(object? obj) => obj is CalorType other && Equals(other);
    public abstract override int GetHashCode();
    public override string ToString() => Name;

    public static bool operator ==(CalorType? left, CalorType? right)
        => ReferenceEquals(left, right) || (left?.Equals(right) ?? false);
    public static bool operator !=(CalorType? left, CalorType? right) => !(left == right);
}

/// <summary>
/// Represents primitive types (INT, FLOAT, BOOL, STRING, VOID).
/// </summary>
public sealed class PrimitiveType : CalorType
{
    public static readonly PrimitiveType Void = new("VOID");
    public static readonly PrimitiveType Int = new("INT");
    public static readonly PrimitiveType Float = new("FLOAT");
    public static readonly PrimitiveType Bool = new("BOOL");
    public static readonly PrimitiveType String = new("STRING");
    public static readonly PrimitiveType Unit = new("UNIT");

    /// <summary>
    /// <c>char</c>. Distinct from <see cref="Int"/> deliberately: collapsing it would make
    /// `char + int` type-check, and C# does promote there, but it would also make a `char`
    /// silently satisfy an `int` parameter, which is the error worth catching.
    /// </summary>
    public static readonly PrimitiveType Char = new("CHAR");

    /// <summary>
    /// <c>decimal</c>. Kept apart from <see cref="Float"/> because C# has no implicit
    /// decimal↔double conversion in either direction — treating them as one type would accept
    /// programs the emitted C# rejects.
    /// </summary>
    public static readonly PrimitiveType Decimal = new("DECIMAL");

    /// <summary>
    /// <c>object</c> — the top type. Everything is assignable TO it and nothing is assignable
    /// FROM it without a cast, which is what <see cref="TypeChecker.IsAssignable"/> implements.
    /// </summary>
    public static readonly PrimitiveType Object = new("OBJECT");

    public override string Name { get; }

    /// <summary>
    /// The spelling the user actually wrote, when it differs from the canonical one for this
    /// type's family. Every integer width collapses to <see cref="Int"/> for CHECKING — that is
    /// the type system's existing design, and width analysis lives in the verifier — but a
    /// diagnostic must still echo `long` for a `long` binding. Without this, resolving the sized
    /// spellings (which previously failed outright with a spurious "Unknown type 'i64'") would
    /// have traded a false error for a message that quietly reports the wrong width.
    /// </summary>
    private readonly string? _surfaceOverride;

    /// <summary>
    /// The surface spelling for a diagnostic. Note the type system collapses every integer
    /// width into a single <see cref="Int"/> primitive and every float width into
    /// <see cref="Float"/> (see <see cref="FromName"/>), so a collapsed primitive carries no
    /// width — it renders as the canonical default (<c>int</c>/<c>double</c>). This is exact for
    /// the only case that reaches here today: an <em>inferred</em> value (an integer literal
    /// is int, a float literal is double). A sized annotation like <c>long</c> does NOT collapse
    /// to <c>int</c> here — the opt-in checker does not resolve sized types at all, so they
    /// surface from their carried width string via <c>ToSurfaceSpelling</c>, not this map.
    /// </summary>
    public override string SurfaceName => _surfaceOverride ?? Name switch
    {
        "INT" => "int",
        "FLOAT" => "double",
        "BOOL" => "bool",
        "STRING" => "string",
        "VOID" => "void",
        "UNIT" => "unit",
        "CHAR" => "char",
        "DECIMAL" => "decimal",
        "OBJECT" => "object",
        _ => Name,
    };

    /// <summary>
    /// The exact C# numeric type of a value of this type — <c>i8</c>, <c>u8</c>, <c>i16</c>,
    /// <c>u16</c>, <c>i32</c>, <c>u32</c>, <c>i64</c>, <c>u64</c>, <c>f32</c> or <c>f64</c> —
    /// when the checker knows it, and <c>null</c> when it knows only the family.
    /// </summary>
    /// <remarks>
    /// Equality ignores the width (every integer width is still <see cref="Int"/> for checking),
    /// so this is consulted only by the implicit-numeric-conversion rule in
    /// <see cref="TypeChecker"/>. The canonical instances (<see cref="Int"/>, <see cref="Float"/>)
    /// carry NO width: they type results the checker computes without tracking width, and an
    /// unknown width must never produce a narrowing error. Declared types, literals and
    /// operator results over known widths carry one.
    /// </remarks>
    public string? NumericWidth { get; }

    /// <summary>
    /// True when a value of this type is an integer constant expression (C# §12.23), which C#
    /// may convert implicitly to a narrower integer type when the value fits (§10.2.11).
    /// </summary>
    internal bool IsIntegerConstant { get; }

    /// <summary>
    /// The value of an integer constant, when known. <c>null</c> with
    /// <see cref="IsIntegerConstant"/> means "a constant whose value the checker does not
    /// compute" (a const field, constant arithmetic); such a value is never reported as narrowing.
    /// </summary>
    internal Int128? IntegerConstantValue { get; }

    /// <summary>
    /// A width-carrying view of a collapsed primitive: equal to the canonical instance (equality
    /// and hashing are on <see cref="Name"/>, so <c>Sized("INT","long") == Int</c>) but rendering
    /// the spelling the user wrote.
    /// </summary>
    private static PrimitiveType Sized(PrimitiveType canonical, string surface, string width)
        => new(canonical.Name, surface, width, false, null);

    /// <summary>The declared <c>int</c>: <see cref="Int"/> with a known 32-bit width.</summary>
    private static readonly PrimitiveType ExactInt32 = new("INT", null, "i32", false, null);

    /// <summary>The declared <c>double</c>: <see cref="Float"/> with a known 64-bit width.</summary>
    private static readonly PrimitiveType ExactDouble = new("FLOAT", null, "f64", false, null);

    /// <summary>
    /// The primitive for an exact C# numeric width (<c>i8</c> … <c>u64</c>, <c>f32</c>, <c>f64</c>).
    /// </summary>
    internal static PrimitiveType ExactNumeric(string width) => width switch
    {
        "i32" => ExactInt32,
        "f64" => ExactDouble,
        "i8" => Sized(Int, "sbyte", width),
        "u8" => Sized(Int, "byte", width),
        "i16" => Sized(Int, "short", width),
        "u16" => Sized(Int, "ushort", width),
        "u32" => Sized(Int, "uint", width),
        "i64" => Sized(Int, "long", width),
        "u64" => Sized(Int, "ulong", width),
        "f32" => Sized(Float, "float", width),
        _ => throw new ArgumentOutOfRangeException(nameof(width), width, null),
    };

    /// <summary>This type, marked as an integer constant with the given value (null: unknown).</summary>
    internal PrimitiveType AsIntegerConstant(Int128? value)
        => new(Name, _surfaceOverride, NumericWidth, true, value);

    /// <summary>This type without the integer-constant mark (a variable initialized by one).</summary>
    internal PrimitiveType WithoutIntegerConstant()
        => IsIntegerConstant ? new(Name, _surfaceOverride, NumericWidth, false, null) : this;

    private PrimitiveType(string name, string? surfaceOverride, string? numericWidth,
        bool isIntegerConstant, Int128? integerConstantValue)
    {
        Name = name;
        _surfaceOverride = surfaceOverride;
        NumericWidth = numericWidth;
        IsIntegerConstant = isIntegerConstant;
        IntegerConstantValue = integerConstantValue;
    }

    private PrimitiveType(string name)
    {
        Name = name;
    }

    public static PrimitiveType? FromName(string name)
    {
        name = name switch
        {
            "System.SByte" => "sbyte",
            "System.Byte" => "byte",
            "System.Int16" => "short",
            "System.UInt16" => "ushort",
            "System.Int32" => "int",
            "System.UInt32" => "uint",
            "System.Int64" => "long",
            "System.UInt64" => "ulong",
            "System.Single" => "float",
            "System.Double" => "double",
            "System.Decimal" => "decimal",
            "System.Boolean" => "bool",
            "System.Char" => "char",
            _ => name
        };
        // The C# surface spelling is single precision; internal FLOAT stays double.
        if (name == "float")
            return ExactNumeric("f32");
        return name.ToUpperInvariant() switch
        {
            "VOID" => Void,
            // Every integer width is one Int for equality. That is the type system's existing
            // choice (I32/I64 already did); the width rides along in NumericWidth, which only
            // the implicit-numeric-conversion rule reads (a declared `long` does not convert to
            // `int`). The SPELLINGS have to resolve, or a documented type reads as
            // "Unknown type 'u32'". docs/syntax-reference/types.md is the authority for this list.
            "INT" or "INT32" or "I32" => ExactInt32,
            "I64" or "INT64" => ExactNumeric("i64"),
            "I8" => ExactNumeric("i8"),
            "SBYTE" => ExactNumeric("i8"),
            "I16" or "INT16" or "SHORT" => ExactNumeric("i16"),
            "U8" or "BYTE" => ExactNumeric("u8"),
            "U16" or "UINT16" or "USHORT" => ExactNumeric("u16"),
            "U32" or "UINT" or "UINT32" => ExactNumeric("u32"),
            "U64" or "UINT64" or "ULONG" => ExactNumeric("u64"),
            "LONG" => ExactNumeric("i64"),
            "FLOAT" or "FLOAT64" or "DOUBLE" or "F64" => ExactDouble,
            "F32" or "SINGLE" => ExactNumeric("f32"),
            "DECIMAL" => Decimal,
            "BOOL" or "BOOLEAN" => Bool,
            "STRING" or "STR" or "SYSTEM.STRING" => String,
            "CHAR" => Char,
            "OBJECT" or "SYSTEM.OBJECT" => Object,
            "UNIT" => Unit,
            _ => null
        };
    }

    public override bool Equals(CalorType? other)
    {
        if (other is PrimitiveType pt) return pt.Name == Name;
        if (other is TypeVariable tv && tv.ResolvedType != null) return tv.ResolvedType.Equals(this);
        return false;
    }

    public override int GetHashCode() => Name.GetHashCode();
}

/// <summary>
/// A type the checker does not model — overwhelmingly a .NET type reached through interop
/// (<c>Type</c>, <c>StringComparison</c>, a class from a <c>using</c>).
///
/// <para>This exists because the alternative is a false positive by construction. The checker
/// has no BCL surface, so it cannot distinguish "external type" from "typo", and reporting
/// <c>Unknown type 'Type'</c> rejected programs that compile and run. The generated C# is
/// compiled regardless, and a genuine typo surfaces there as CS0246 with a better message than
/// this checker could produce — so the signal is deferred, not lost.</para>
///
/// <para>Assignability is permissive in both directions: nothing is known about the type, and
/// guessing in either direction would be inventing a verdict.</para>
/// </summary>
public sealed class ExternalType : CalorType
{
    public override string Name { get; }

    public ExternalType(string name) => Name = name;

    public override bool Equals(CalorType? other) => other is ExternalType et && et.Name == Name;
    public override int GetHashCode() => Name.GetHashCode();
}

/// <summary>
/// An array, <c>T[]</c> or <c>T[,]</c>. A distinct kind rather than a <see cref="GenericInstanceType"/> named
/// "Array" so diagnostics echo <c>int[]</c> — a spelling the user can actually write — instead of
/// <c>Array&lt;int&gt;</c>, which is the #741 rule this file already applies to primitives.
/// </summary>
public sealed class ArrayType : CalorType
{
    public CalorType ElementType { get; }
    public int Rank { get; }
    public override string Name => FormatName(surface: false);
    public override string SurfaceName => FormatName(surface: true);

    public ArrayType(CalorType elementType, int rank = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rank, 1);
        ElementType = elementType ?? throw new ArgumentNullException(nameof(elementType));
        Rank = rank;
    }

    public override bool Equals(CalorType? other)
        => other is ArrayType at && at.Rank == Rank && at.ElementType.Equals(ElementType);

    public override int GetHashCode() => HashCode.Combine(Rank, ElementType);

    private string FormatName(bool surface)
    {
        var ranks = $"[{new string(',', Rank - 1)}]";
        var element = ElementType;
        while (element is ArrayType array)
        {
            ranks += $"[{new string(',', array.Rank - 1)}]";
            element = array.ElementType;
        }
        return (surface ? element.SurfaceName : element.Name) + ranks;
    }
}

/// <summary>
/// A supported nullable reference.
/// </summary>
public sealed class NullableReferenceType : CalorType
{
    public CalorType ReferentType { get; }
    public override string Name => $"?{ReferentType.Name}";
    public override string SurfaceName => $"{ReferentType.SurfaceName}?";

    // Preserve the old checker's rejection of expanded nullable locals until #1385 can
    // take ownership. Raw inline annotations were previously unmodeled, not enforced.
    internal bool RequiresTransitionalAssignmentCheck { get; }

    public NullableReferenceType(CalorType referentType)
        : this(referentType, requiresTransitionalAssignmentCheck: false)
    {
    }

    internal NullableReferenceType(CalorType referentType, bool requiresTransitionalAssignmentCheck)
    {
        ReferentType = referentType ?? throw new ArgumentNullException(nameof(referentType));
        if (referentType is not (ExternalType or ArrayType)
            && referentType is not GenericInstanceType { NativeDeclaration.IsStruct: false }
            && !referentType.Equals(PrimitiveType.String)
            && !referentType.Equals(PrimitiveType.Object))
            throw new ArgumentException("A supported reference type is required.", nameof(referentType));
        RequiresTransitionalAssignmentCheck = requiresTransitionalAssignmentCheck;
    }

    public override bool Equals(CalorType? other)
        => other is NullableReferenceType nullable && ReferentType.Equals(nullable.ReferentType);

    public override int GetHashCode() => HashCode.Combine("NullableReference", ReferentType);
}

/// <summary>
/// A nullable value type such as <c>int?</c>.
/// </summary>
public sealed class NullableValueType : CalorType
{
    public CalorType UnderlyingType { get; }
    public override string Name => $"?{UnderlyingType.Name}";
    public override string SurfaceName => $"{UnderlyingType.SurfaceName}?";

    public NullableValueType(CalorType underlyingType)
    {
        UnderlyingType = underlyingType ?? throw new ArgumentNullException(nameof(underlyingType));
    }

    public override bool Equals(CalorType? other)
        => other is NullableValueType nullable && UnderlyingType.Equals(nullable.UnderlyingType);

    public override int GetHashCode() => HashCode.Combine("NullableValue", UnderlyingType);
}

/// <summary>
/// Represents a record type with named fields.
/// </summary>
public sealed class RecordType : CalorType
{
    public override string Name { get; }
    public IReadOnlyList<RecordField> Fields { get; }

    public RecordType(string name, IReadOnlyList<RecordField> fields)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Fields = fields ?? throw new ArgumentNullException(nameof(fields));
    }

    public RecordField? GetField(string name)
        => Fields.FirstOrDefault(f => f.Name == name);

    public override bool Equals(CalorType? other)
        => other is RecordType rt && rt.Name == Name;

    public override int GetHashCode() => Name.GetHashCode();
}

/// <summary>
/// Represents a field in a record type.
/// </summary>
public sealed class RecordField
{
    public string Name { get; }
    public CalorType Type { get; }
    public bool HasDefault { get; }

    public RecordField(string name, CalorType type, bool hasDefault = false)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Type = type ?? throw new ArgumentNullException(nameof(type));
        HasDefault = hasDefault;
    }
}

/// <summary>
/// Represents a discriminated union type.
/// </summary>
public sealed class UnionType : CalorType
{
    internal static UnionType FromDeclaration(Ast.UnionTypeDefinitionNode declaration) =>
        new(declaration.Name, declaration.Variants.Select(v => new UnionVariant(v.Name, [])).ToArray());

    public override string Name { get; }
    public IReadOnlyList<UnionVariant> Variants { get; }

    public UnionType(string name, IReadOnlyList<UnionVariant> variants)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Variants = variants ?? throw new ArgumentNullException(nameof(variants));
    }

    public UnionVariant? GetVariant(string name)
        => Variants.FirstOrDefault(v => v.Name == name);

    public override bool Equals(CalorType? other)
        => other is UnionType ut && ut.Name == Name;

    public override int GetHashCode() => Name.GetHashCode();
}

/// <summary>
/// Represents a variant in a discriminated union.
/// </summary>
public sealed class UnionVariant
{
    public string Name { get; }
    public IReadOnlyList<RecordField> Fields { get; }

    public UnionVariant(string name, IReadOnlyList<RecordField> fields)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Fields = fields ?? throw new ArgumentNullException(nameof(fields));
    }
}

/// <summary>
/// Represents a function type.
/// </summary>
public sealed class FunctionType : CalorType
{
    public IReadOnlyList<CalorType> ParameterTypes { get; }
    public IReadOnlyList<string>? ParameterNames { get; }
    public IReadOnlyList<ParameterModifier>? ParameterModifiers { get; }
    public string? DelegateName { get; }
    public CalorType ReturnType { get; }
    public override string Name
    {
        get
        {
            var paramStr = string.Join(", ", ParameterTypes.Select(p => p.Name));
            return $"({paramStr}) -> {ReturnType.Name}";
        }
    }
    public override string SurfaceName
    {
        get
        {
            var paramStr = string.Join(", ", ParameterTypes.Select(p => p.SurfaceName));
            return $"({paramStr}) -> {ReturnType.SurfaceName}";
        }
    }

    public FunctionType(IReadOnlyList<CalorType> parameterTypes, CalorType returnType)
        : this(parameterTypes, returnType, null)
    {
    }

    public FunctionType(
        IReadOnlyList<CalorType> parameterTypes,
        CalorType returnType,
        IReadOnlyList<string>? parameterNames)
        : this(parameterTypes, returnType, parameterNames, null)
    {
    }

    public FunctionType(
        IReadOnlyList<CalorType> parameterTypes,
        CalorType returnType,
        IReadOnlyList<string>? parameterNames,
        IReadOnlyList<ParameterModifier>? parameterModifiers)
        : this(parameterTypes, returnType, parameterNames, parameterModifiers, null)
    {
    }

    public FunctionType(
        IReadOnlyList<CalorType> parameterTypes,
        CalorType returnType,
        IReadOnlyList<string>? parameterNames,
        IReadOnlyList<ParameterModifier>? parameterModifiers,
        string? delegateName)
    {
        ParameterTypes = parameterTypes ?? throw new ArgumentNullException(nameof(parameterTypes));
        ReturnType = returnType ?? throw new ArgumentNullException(nameof(returnType));
        ParameterNames = parameterNames;
        ParameterModifiers = parameterModifiers;
        DelegateName = delegateName;
    }

    public override bool Equals(CalorType? other)
    {
        if (other is not FunctionType ft) return false;
        if (DelegateName != null || ft.DelegateName != null)
        {
            if (!string.Equals(DelegateName, ft.DelegateName, StringComparison.Ordinal))
                return false;
        }
        if (!ReturnType.Equals(ft.ReturnType)) return false;
        if (ParameterTypes.Count != ft.ParameterTypes.Count) return false;
        return ParameterTypes.Zip(ft.ParameterTypes).All(pair => pair.First.Equals(pair.Second));
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add("Function");
        hash.Add(DelegateName, StringComparer.Ordinal);
        hash.Add(ReturnType);
        foreach (var p in ParameterTypes)
            hash.Add(p);
        return hash.ToHashCode();
    }
}

/// <summary>
/// Represents a refinement type: a base type constrained by a predicate.
/// E.g., NatInt is int where # >= 0.
/// At runtime, refinement types erase to their base type.
///
/// <para>A named refinement (<c>§RTYPE</c>) is nominal: its identity includes
/// <see cref="RefinementName"/>, so <c>Nat</c> and <c>Pos</c> over the same <c>int</c> are
/// different types and neither is assignable to the other. Before #1530 every named refinement's
/// <see cref="PredicateText"/> was <c>#&lt;base&gt;</c>, so any two refinements of one base compared
/// equal and one could be bound or passed where the other was expected.</para>
/// </summary>
public sealed class RefinedType : CalorType
{
    public CalorType BaseType { get; }
    public string PredicateText { get; }
    public Ast.ExpressionNode Predicate { get; }

    /// <summary>The <c>§RTYPE</c> name, or null for an anonymous refinement.</summary>
    public string? RefinementName { get; }

    public override string Name => RefinementName is null
        ? $"{BaseType.Name}{{{PredicateText}}}"
        : $"{BaseType.Name}{{{RefinementName}}}";
    public override string SurfaceName => RefinementName
        ?? $"{BaseType.SurfaceName}{{{PredicateText}}}";

    public RefinedType(
        CalorType baseType,
        string predicateText,
        Ast.ExpressionNode predicate,
        string? refinementName = null)
    {
        BaseType = baseType ?? throw new ArgumentNullException(nameof(baseType));
        PredicateText = predicateText ?? throw new ArgumentNullException(nameof(predicateText));
        Predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
        RefinementName = refinementName;
    }

    public override bool Equals(CalorType? other)
    {
        if (other is RefinedType rt)
            return BaseType.Equals(rt.BaseType)
                && PredicateText == rt.PredicateText
                && string.Equals(RefinementName, rt.RefinementName, StringComparison.Ordinal);
        return false;
    }

    public override int GetHashCode()
        => HashCode.Combine("Refined", BaseType, PredicateText, RefinementName);
}

/// <summary>
/// Represents the null literal. It is only assignable to nullable targets and unmodeled external
/// references, never to a known non-null value.
/// </summary>
public sealed class NullType : CalorType
{
    public static readonly NullType Instance = new();

    public override string Name => "<null>";
    public override string SurfaceName => "null";

    private NullType() { }

    public override bool Equals(CalorType? other) => other is NullType;
    public override int GetHashCode() => "<null>".GetHashCode();
}

/// <summary>
/// Represents a non-returning expression, such as a throw expression. It is assignable to any
/// successful target without reclassifying checker errors or unmodeled expressions as non-null.
/// </summary>
public sealed class NeverType : CalorType
{
    public static readonly NeverType Instance = new();

    public override string Name => "NEVER";
    public override string SurfaceName => "never";

    private NeverType() { }

    public override bool Equals(CalorType? other) => other is NeverType;
    public override int GetHashCode() => "NEVER".GetHashCode();
}

/// <summary>
/// Represents an unknown/error type used during type checking.
/// </summary>
public sealed class ErrorType : CalorType
{
    public static readonly ErrorType Instance = new();

    public override string Name => "<error>";

    private ErrorType() { }

    public override bool Equals(CalorType? other) => other is ErrorType;
    public override int GetHashCode() => "<error>".GetHashCode();
}

/// <summary>
/// Represents a type variable for inference.
/// </summary>
public sealed class TypeVariable : CalorType
{
    private static int _counter;

    public int Id { get; }
    public CalorType? ResolvedType { get; private set; }
    public override string Name => ResolvedType?.Name ?? $"T{Id}";
    public override string SurfaceName => ResolvedType?.SurfaceName ?? $"T{Id}";

    public TypeVariable()
    {
        Id = Interlocked.Increment(ref _counter);
    }

    public void Resolve(CalorType type)
    {
        if (ResolvedType != null)
            throw new InvalidOperationException("Type variable already resolved");
        ResolvedType = type;
    }

    public override bool Equals(CalorType? other)
    {
        if (other is TypeVariable tv)
            return Id == tv.Id || (ResolvedType != null && ResolvedType.Equals(tv.ResolvedType ?? (CalorType)tv));
        if (ResolvedType != null)
            return ResolvedType.Equals(other);
        return false;
    }

    public override int GetHashCode() => Id.GetHashCode();
}

/// <summary>
/// Represents a type parameter (e.g., T in List&lt;T&gt;).
/// Used during type checking to track type parameters declared in generic functions/classes.
/// </summary>
public sealed class TypeParameterType : CalorType
{
    public override string Name { get; }
    public IReadOnlyList<Ast.TypeConstraintNode> Constraints { get; }

    public TypeParameterType(string name, IReadOnlyList<Ast.TypeConstraintNode> constraints)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Constraints = constraints ?? Array.Empty<Ast.TypeConstraintNode>();
    }

    public TypeParameterType(string name)
        : this(name, Array.Empty<Ast.TypeConstraintNode>())
    {
    }

    public override bool Equals(CalorType? other)
        => other is TypeParameterType tpt && tpt.Name == Name;

    public override int GetHashCode() => Name.GetHashCode();
}

/// <summary>
/// Represents an instantiated generic type (e.g., List&lt;int&gt;, Dictionary&lt;string, T&gt;).
/// Used during type checking to track generic type instantiations.
/// </summary>
public sealed class GenericInstanceType : CalorType
{
    public string BaseName { get; }
    internal ClassDefinitionNode? NativeDeclaration { get; init; }
    public IReadOnlyList<CalorType> TypeArguments { get; }
    public override string Name
    {
        get
        {
            if (TypeArguments.Count == 0) return BaseName;
            var argsStr = string.Join(", ", TypeArguments.Select(a => a.Name));
            return $"{BaseName}<{argsStr}>";
        }
    }
    public override string SurfaceName
    {
        get
        {
            if (TypeArguments.Count == 0) return BaseName;
            var argsStr = string.Join(", ", TypeArguments.Select(a => a.SurfaceName));
            return $"{BaseName}<{argsStr}>";
        }
    }

    public GenericInstanceType(string baseName, IReadOnlyList<CalorType> typeArguments)
    {
        BaseName = baseName ?? throw new ArgumentNullException(nameof(baseName));
        TypeArguments = typeArguments ?? throw new ArgumentNullException(nameof(typeArguments));
    }

    public override bool Equals(CalorType? other)
    {
        if (other is not GenericInstanceType git) return false;
        if (BaseName != git.BaseName) return false;
        if (TypeArguments.Count != git.TypeArguments.Count) return false;
        return TypeArguments.Zip(git.TypeArguments).All(pair => pair.First.Equals(pair.Second));
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(BaseName);
        foreach (var arg in TypeArguments)
            hash.Add(arg);
        return hash.ToHashCode();
    }
}
