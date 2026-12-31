using System.Collections.Frozen;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding.BoundTypes;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Binding;

/// <summary>
/// Stable structural identity for a bound symbol.
/// </summary>
public readonly record struct SymbolId
{
    private readonly IdentityPath? _path;

    public string Value => _path?.Value ?? string.Empty;
    public bool IsNone => _path == null;
    public static SymbolId None => default;

    public SymbolId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        _path = new IdentityPath(null, value);
    }

    private SymbolId(IdentityPath path) => _path = path;

    public static SymbolId Create(params string[] components)
    {
        ArgumentNullException.ThrowIfNull(components);
        if (components.Length == 0)
            throw new ArgumentException("At least one structural component is required.", nameof(components));

        return new SymbolId("calor://" + string.Join("/", components.Select(Escape)));
    }

    public SymbolId Append(params string[] components)
    {
        ArgumentNullException.ThrowIfNull(components);
        if (components.Length == 0)
            return this;
        if (IsNone)
            return Create(components);

        var suffix = components.Length switch
        {
            1 => string.Concat("/", Escape(components[0])),
            2 => string.Concat("/", Escape(components[0]), "/", Escape(components[1])),
            3 => string.Concat("/", Escape(components[0]), "/", Escape(components[1]), "/", Escape(components[2])),
            _ => "/" + string.Join("/", components.Select(Escape))
        };
        return new SymbolId(new IdentityPath(_path, suffix));
    }

    internal SymbolId AppendEscapedSuffix(string suffix)
    {
        if (IsNone || !suffix.StartsWith("/", StringComparison.Ordinal))
            throw new InvalidOperationException("An escaped identity suffix requires a parent and separator.");
        return new SymbolId(new IdentityPath(_path, suffix));
    }

    public override string ToString() => IsNone ? "<none>" : Value;

    public bool Equals(SymbolId other)
    {
        if (ReferenceEquals(_path, other._path)) return true;
        if (_path == null || other._path == null
            || _path.Length != other._path.Length || _path.Hash != other._path.Hash) return false;
        var left = _path;
        var right = other._path;
        var leftIndex = left.Segment.Length - 1;
        var rightIndex = right.Segment.Length - 1;
        while (left != null && right != null)
        {
            if (ReferenceEquals(left, right) && leftIndex == rightIndex) return true;
            if (left.Segment[leftIndex--] != right.Segment[rightIndex--]) return false;
            if (leftIndex < 0)
            {
                left = left.Parent;
                if (left != null) leftIndex = left.Segment.Length - 1;
            }
            if (rightIndex < 0)
            {
                right = right.Parent;
                if (right != null) rightIndex = right.Segment.Length - 1;
            }
        }
        return left == null && right == null;
    }

    public override int GetHashCode() => _path?.Hash ?? 0;

    private sealed class IdentityPath
    {
        public IdentityPath? Parent { get; }
        public string Segment { get; }
        public int Length { get; }
        public int Hash { get; }
        private string? _value;

        public IdentityPath(IdentityPath? parent, string segment)
        {
            Parent = parent;
            Segment = segment;
            Length = checked((parent?.Length ?? 0) + segment.Length);
            var hash = parent?.Hash ?? unchecked((int)2166136261);
            foreach (var character in segment) hash = unchecked((hash ^ character) * 16777619);
            Hash = hash;
            if (parent == null) _value = segment;
        }

        public string Value
        {
            get
            {
                if (_value != null) return _value;
                var value = string.Create(Length, this, static (target, path) =>
                {
                    var end = target.Length;
                    for (IdentityPath? current = path; current != null; current = current.Parent)
                    {
                        end -= current.Segment.Length;
                        current.Segment.AsSpan().CopyTo(target[end..]);
                    }
                });
                return Interlocked.CompareExchange(ref _value, value, null) ?? value;
            }
        }
    }

    private static string Escape(string component) =>
        Uri.EscapeDataString(component ?? throw new ArgumentNullException(nameof(component)));
}

public enum BindingDiagnosticDisposition
{
    CompilationError,
    AnalysisOnly
}

public enum BindingReceivingBoundary
{
    None,
    Initializer,
    NativeReturn,
    MethodArgument
}

public enum BindingReceivingShape
{
    None,
    ScalarString,
    Array,
    Generic,
    Nominal,
    Unsupported
}

/// <summary>
/// Binder provenance and structural receiving context, not a null-state proof.
/// Array/generic/nominal shapes are emitted only by their bounded structural
/// checks; unsupported and unresolved references retain separate shapes.
/// </summary>
public sealed record BindingDiagnosticContext(
    BindingReceivingBoundary Boundary,
    BindingReceivingShape Shape)
{
    // Provenance of an actual prior applicability error, not general activation.
    public bool ReplacesNativeOverloadError { get; init; }

    public static BindingDiagnosticContext General { get; } =
        new(BindingReceivingBoundary.None, BindingReceivingShape.None);

    public static BindingDiagnosticContext For(BindingReceivingBoundary boundary, BoundType target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new(boundary, target switch
        {
            NominalBoundType nominal when TypeIdentity.Canonicalize(nominal.QualifiedName) == "STRING"
                || nominal.QualifiedName == "System.String"
                => BindingReceivingShape.ScalarString,
            NominalBoundType => BindingReceivingShape.Nominal,
            ArrayBoundType => BindingReceivingShape.Array,
            GenericInstantiationBoundType => BindingReceivingShape.Generic,
            _ => BindingReceivingShape.Unsupported
        });
    }
}

public sealed record BindingDiagnosticRule(
    string Code,
    BindingDiagnosticDisposition Disposition,
    string Justification,
    int OwningIssue);

public sealed record BindingReceivingRule(
    string Code,
    BindingDiagnosticContext Context,
    BindingDiagnosticRule Policy);

/// <summary>
/// Current production/analysis routing. New binder Error-capable emissions must
/// be explicitly cataloged and pass the source-site ratchet before shipping.
/// </summary>
public static class BindingDiagnosticPolicy
{
    public static IReadOnlyDictionary<string, BindingDiagnosticRule> Catalog { get; } =
        new BindingDiagnosticRule[]
        {
            Active(DiagnosticCode.DuplicateDefinition, "Duplicate declarations are already compilation errors."),
            Active(DiagnosticCode.DuplicateFunctionSignature, "Duplicate callable signatures are already compilation errors."),
            Active(DiagnosticCode.AmbiguousOverload, "Ambiguous internal overload selection is already a compilation error."),
            Active(DiagnosticCode.NoMatchingOverload, "Failed internal overload selection is already a compilation error."),
            Active(DiagnosticCode.BindRequiresTypeOrInitializer, "A missing binding type/value is already a compilation error."),
            Active(DiagnosticCode.BindArrayToConcreteCollection, "Array-to-concrete-collection mismatches are already compilation errors; native calls use selected metadata."),
            Active(DiagnosticCode.InstanceMemberInStaticContext, "Illegal static-context member access is already a compilation error."),
            new(DiagnosticCode.InvalidReference, BindingDiagnosticDisposition.CompilationError,
                "Invalid module instance shapes and extension declaration containers must fail before C# emission.", 1619),
            Active(DiagnosticCode.EffectRowMisplaced, "Effect-row declaration placement is already enforced."),
            Active(DiagnosticCode.EffectVariableScope, "Unbound effect-row variables are already enforced."),
            Active(DiagnosticCode.MissingCallableEffectRow, "0.30 decision D2: an omitted callback parameter or return row is a hard error before the effect pass; '! unknown' is the explicit spelling."),
            new(DiagnosticCode.InvalidByReferenceOperand, BindingDiagnosticDisposition.CompilationError,
                "A ref/out/in operand C# cannot pass by reference would otherwise fail only in generated C# (Calor1002); D1 RO-LV-2/RO-DECL-2.", 943),
            new(DiagnosticCode.WriteToReadOnlyLocal, BindingDiagnosticDisposition.CompilationError,
                "A write to an immutable let binding or a counted-loop variable would otherwise compile silently (the C# local is not readonly); D1 RO-LV-1.", 1550),
            Analysis(DiagnosticCode.ExpectedTypeName, "Parser owns the user-facing missing-type error; binder recovery is not a new activation.", 1396),
            Analysis(DiagnosticCode.UndefinedReference, "Incomplete binding/resolution can report false positives; preserve the current analysis-only exception.", 1396),
            Analysis(DiagnosticCode.TypeMismatch, "Binder variable-use recovery is not full production type checking; cross-pass ownership must remain explicit.", 1397),
            Analysis(DiagnosticCode.BindReassignsImmutable, "General mutable/rebind validation is outside the nullability receiving-boundary activation.", 1396),
            Analysis(DiagnosticCode.BindRebindTypeMismatch, "General rebind type checks retain their current analysis-only disposition.", 1396),
            Analysis(DiagnosticCode.AnalysisICE, "A failed best-effort member analysis is not a successful safety result or a new production gate.", 1396),
            Analysis(DiagnosticCode.SignatureUnresolved, "MetadataBinderResult.ToDiagnostics accepts caller-selected severity; it is internal measurement/resolution evidence, not production enforcement.", 1396),
            Analysis(DiagnosticCode.NullableToNonNullableBinding, "Nullability activation requires explicit receiving shape and its staged prerequisites.", 1385),
            Analysis(DiagnosticCode.NullableReturnFromNonNullable, "Nullability activation requires explicit receiving shape and its staged prerequisites.", 1385),
            Analysis(DiagnosticCode.NullableArgumentToNonNullableParameter, "Nullability activation requires explicit receiving shape and its staged prerequisites.", 1385)
        }.ToFrozenDictionary(rule => rule.Code, StringComparer.Ordinal);

    public static IReadOnlyList<BindingReceivingRule> ReceivingRules { get; } = CreateReceivingRules();

    public static BindingDiagnosticRule GetRule(string code, BindingDiagnosticContext? context = null)
    {
        if (!Catalog.TryGetValue(code, out var rule))
            throw new InvalidOperationException($"Unclassified binder diagnostic '{code}'. Add an explicit routing rule and source-site coverage.");

        if (context is not null)
        {
            var receiving = ReceivingRules.FirstOrDefault(candidate =>
                candidate.Code == code && candidate.Context == context);
            receiving ??= ReceivingRules.FirstOrDefault(candidate =>
                candidate.Code == code
                && candidate.Context.Boundary == context.Boundary
                && candidate.Context.Shape == context.Shape
                && !candidate.Context.ReplacesNativeOverloadError);
            if (receiving is not null)
                return receiving.Policy;
        }
        return rule;
    }

    public static bool IsCompilationError(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        if (!diagnostic.IsError)
            return false;
        // This helper also receives non-binder diagnostics in existing callers.
        if (diagnostic.BindingContext is null && !Catalog.ContainsKey(diagnostic.Code))
            return false;
        return GetRule(diagnostic.Code, diagnostic.BindingContext).Disposition
            == BindingDiagnosticDisposition.CompilationError;
    }

    public static bool IsAnalysisOnly(Diagnostic diagnostic) =>
        diagnostic.IsError && diagnostic.BindingContext is not null
        && GetRule(diagnostic.Code, diagnostic.BindingContext).Disposition == BindingDiagnosticDisposition.AnalysisOnly;

    public static void PropagateCompilationErrors(IEnumerable<Diagnostic> source, DiagnosticBag destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        foreach (var diagnostic in source.Where(IsCompilationError))
        {
            if (destination.Any(existing =>
                    existing.Code == diagnostic.Code && existing.Span == diagnostic.Span
                    && existing.Message == diagnostic.Message && existing.Severity == diagnostic.Severity))
                continue;
            destination.Add(diagnostic);
        }
        if (source is DiagnosticBag bag)
            PropagateFixesToExistingDiagnostics(bag, destination);
    }

    internal static void PropagateFixesToExistingDiagnostics(DiagnosticBag source, DiagnosticBag destination)
    {
        var active = source.Where(IsCompilationError).ToArray();
        destination.ImportMatchingFixes(source.DiagnosticsWithFixes.Where(fix => active.Any(diagnostic =>
            diagnostic.Code == fix.Code && diagnostic.Span == fix.Span
            && diagnostic.Severity == fix.Severity && diagnostic.FilePath == fix.FilePath
            && diagnostic.Message == fix.Message)));
    }

    private static BindingDiagnosticRule Active(string code, string reason) =>
        new(code, BindingDiagnosticDisposition.CompilationError, reason, 1396);

    private static BindingDiagnosticRule Analysis(string code, string reason, int issue) =>
        new(code, BindingDiagnosticDisposition.AnalysisOnly, reason, issue);

    private static IReadOnlyList<BindingReceivingRule> CreateReceivingRules()
    {
        var boundaries = new[]
        {
            (DiagnosticCode.NullableToNonNullableBinding, BindingReceivingBoundary.Initializer),
            (DiagnosticCode.NullableReturnFromNonNullable, BindingReceivingBoundary.NativeReturn),
            (DiagnosticCode.NullableArgumentToNonNullableParameter, BindingReceivingBoundary.MethodArgument)
        };
        return Array.AsReadOnly(boundaries.SelectMany(boundary =>
            Enum.GetValues<BindingReceivingShape>().Select(shape => new BindingReceivingRule(
                boundary.Item1, new(boundary.Item2, shape),
                shape is BindingReceivingShape.ScalarString
                    or BindingReceivingShape.Array
                    or BindingReceivingShape.Generic
                    or BindingReceivingShape.Nominal
                    ? new BindingDiagnosticRule(
                        boundary.Item1,
                        BindingDiagnosticDisposition.CompilationError,
                        shape == BindingReceivingShape.ScalarString
                            ? "Stage A activates scalar STRING receiving boundaries."
                            : "Bounded receiving policy: Stage B shapes plus the deliberate closed source-reference generic extension.",
                        shape == BindingReceivingShape.ScalarString ? 1385 : 1402)
                    : Analysis(
                        boundary.Item1,
                        "No bounded supported receiving shape was established; keep unsupported and context-free findings analysis-only.",
                        1402))))
            .Append(new BindingReceivingRule(
                DiagnosticCode.NullableArgumentToNonNullableParameter,
                new(BindingReceivingBoundary.MethodArgument, BindingReceivingShape.ScalarString)
                {
                    ReplacesNativeOverloadError = true
                },
                new(DiagnosticCode.NullableArgumentToNonNullableParameter,
                    BindingDiagnosticDisposition.CompilationError,
                    "A resolved native scalar STRING input replaces an actual prior overload rejection; other nullable inputs await Stage A.",
                    1383)))
            .ToArray());
    }
}

public static class SymbolSourceIdentity
{
    public static string Canonicalize(string? sourceIdentity)
    {
        if (string.IsNullOrWhiteSpace(sourceIdentity))
            return "<memory>";

        var normalized = sourceIdentity.Replace('\\', '/').Trim();
        if (normalized.StartsWith("workspace:", StringComparison.Ordinal)
            || normalized.StartsWith("canonical:", StringComparison.Ordinal))
        {
            return normalized;
        }

        if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile)
                return CanonicalizePath(uri.LocalPath);

            return $"uri:{uri.Scheme}:{uri.Host}{uri.AbsolutePath}".TrimEnd('/');
        }

        return Path.IsPathRooted(normalized)
            ? CanonicalizePath(normalized)
            : normalized.TrimStart('.', '/');
    }

    private static string CanonicalizePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var projectRoot = FindProjectRoot(Path.GetDirectoryName(fullPath));
        if (projectRoot != null)
        {
            return "workspace:" + Path.GetRelativePath(projectRoot, fullPath)
                .Replace('\\', '/');
        }

        var segments = fullPath.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        return "path:" + string.Join('/', segments.TakeLast(Math.Min(3, segments.Length)));
    }

    private static string? FindProjectRoot(string? directory)
    {
        while (!string.IsNullOrEmpty(directory))
        {
            try
            {
                if (Directory.Exists(Path.Combine(directory, ".git"))
                    || File.Exists(Path.Combine(directory, "Directory.Build.props"))
                    || File.Exists(Path.Combine(directory, "global.json")))
                {
                    return directory;
                }
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }

            directory = Directory.GetParent(directory)?.FullName;
        }

        return null;
    }
}

/// <summary>
/// Exact type identity used by overload resolution. Aliases for the same Calor
/// type normalize together, while distinct numeric and nominal types do not.
/// </summary>
public static class TypeIdentity
{
    internal static bool TrySplitNativeArray(string typeName, out string element, out int rank)
    {
        if (typeName.TrimEnd().EndsWith(']')
            && Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseTypeName(typeName)
            is Microsoft.CodeAnalysis.CSharp.Syntax.ArrayTypeSyntax { ContainsDiagnostics: false } array)
        {
            rank = array.RankSpecifiers[0].Rank;
            element = array.RankSpecifiers.Count == 1
                ? array.ElementType.ToString()
                : array.WithRankSpecifiers(array.RankSpecifiers.RemoveAt(0)).ToString();
            return true;
        }
        element = string.Empty;
        rank = 0;
        return false;
    }

    /// <summary>
    /// Produces the metadata-style lookup identity used for declared generic
    /// types while preserving namespace and nested-type qualification.
    /// Constructed spellings such as <c>Alpha.Outer&lt;T&gt;.Inner&lt;U,V&gt;</c>
    /// become <c>Alpha.Outer`1.Inner`2</c>. An explicit arity applies to the
    /// final type segment when the caller stores generic arguments separately.
    /// </summary>
    public static string ToLookupName(string typeName, int? explicitArity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeName);
        var type = StripLookupDecorators(typeName.Trim());
        const string globalPrefix = "global::";
        if (type.StartsWith(globalPrefix, StringComparison.Ordinal))
            type = type[globalPrefix.Length..];

        var builder = new System.Text.StringBuilder(type.Length);
        for (var index = 0; index < type.Length;)
        {
            if (type[index] != '<')
            {
                if (!char.IsWhiteSpace(type[index]))
                    builder.Append(type[index]);
                index++;
                continue;
            }

            var depth = 0;
            var arity = 1;
            var close = -1;
            for (var nested = index + 1; nested < type.Length; nested++)
            {
                switch (type[nested])
                {
                    case '<':
                    case '(':
                    case '[':
                        depth++;
                        break;
                    case ')':
                    case ']':
                        depth--;
                        break;
                    case '>':
                        if (depth == 0)
                        {
                            close = nested;
                        }
                        else
                        {
                            depth--;
                        }
                        break;
                    case ',' when depth == 0:
                        arity++;
                        break;
                }

                if (close >= 0)
                    break;
            }

            if (close < 0)
            {
                builder.Append(type[index..]);
                break;
            }

            builder.Append('`').Append(arity);
            index = close + 1;
        }

        var lookupName = builder.ToString();
        if (explicitArity is > 0)
        {
            var finalSeparator = lookupName.LastIndexOf('.');
            var finalSegment = lookupName[(finalSeparator + 1)..];
            if (!finalSegment.Contains('`'))
                lookupName += $"`{explicitArity.Value}";
        }

        return lookupName;
    }

    private static string StripLookupDecorators(string type)
    {
        while (type.StartsWith('?') && type.Length > 1)
            type = type[1..].TrimStart();

        while (type.Length > 1)
        {
            if (type.EndsWith('?') || type.EndsWith('*'))
            {
                type = type[..^1].TrimEnd();
                continue;
            }

            if (!type.EndsWith(']'))
                break;

            var openBracket = type.LastIndexOf('[');
            if (openBracket <= 0
                || type[(openBracket + 1)..^1].Any(character => character != ','))
            {
                break;
            }

            type = type[..openBracket].TrimEnd();
        }

        return type;
    }

    public static string Canonicalize(string typeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeName);
        var type = typeName.Trim();

        if (AttributeHelper.TryUnwrapNullableAnnotation(type, out var nullableReferent))
            return $"{Canonicalize(nullableReferent)}?";

        if (TryStripPostfix(type, out var elementType, out var postfix))
            return Canonicalize(elementType) + postfix;

        if (TrySplitGeneric(type, out var genericName, out var arguments))
        {
            var canonicalName = genericName.Trim();
            return $"{canonicalName}<{string.Join(",", arguments.Select(Canonicalize))}>";
        }

        return type.ToLowerInvariant() switch
        {
            "i8" or "sbyte" or "int[bits=8][signed=true]" => "INT[bits=8][signed=true]",
            "u8" or "byte" or "int[bits=8][signed=false]" => "INT[bits=8][signed=false]",
            "i16" or "short" or "int[bits=16][signed=true]" => "INT[bits=16][signed=true]",
            "u16" or "ushort" or "int[bits=16][signed=false]" => "INT[bits=16][signed=false]",
            "i32" or "int" or "int32" or "int[bits=32][signed=true]" => "INT",
            "u32" or "uint" or "uint32" or "int[bits=32][signed=false]" => "UINT",
            "i64" or "long" or "int64" or "int[bits=64][signed=true]" => "LONG",
            "u64" or "ulong" or "uint64" or "int[bits=64][signed=false]" => "ULONG",
            "f32" or "single" or "float[bits=32]" => "FLOAT[bits=32]",
            // The C# keyword `float` is single precision. The comparison is case-insensitive,
            // so the canonical double spelling `FLOAT` also lowers to "float": only the exact
            // lowercase keyword is the single-precision type. Mapping `float` to FLOAT made the
            // binder read a declared `float` as double, so `Scale(1.5f)` against
            // `Scale (float:x)` was Calor0208 and `celsius + 273.15` passed as double.
            "float" when type == "float" => "FLOAT[bits=32]",
            "f64" or "float" or "double" => "FLOAT",
            "dec" or "decimal" => "DECIMAL",
            "char" when type is "char" or "CHAR" => "CHAR",
            "str" or "string" => "STRING",
            "bool" or "boolean" => "BOOL",
            "any" or "object" or "unknown" => "OBJECT",
            "void" => "VOID",
            "never" => "NEVER",
            _ => type,
        };
    }

    /// <summary>
    /// The canonical spellings <see cref="Canonicalize(string)"/> produces for
    /// the built-in types — the ones that provably cannot be a function type.
    /// </summary>
    private static readonly HashSet<string> ProvablyNonFunctionCanonicalNames = new(StringComparer.Ordinal)
    {
        "INT", "UINT", "LONG", "ULONG", "DECIMAL", "CHAR", "STRING", "BOOL", "OBJECT", "VOID", "NEVER",
        "FLOAT", "FLOAT[bits=32]",
        "INT[bits=8][signed=true]", "INT[bits=8][signed=false]",
        "INT[bits=16][signed=true]", "INT[bits=16][signed=false]",
        "INT[bits=32][signed=true]", "INT[bits=32][signed=false]",
        "INT[bits=64][signed=true]", "INT[bits=64][signed=false]",
    };

    /// <summary>
    /// v0.17 R2, round-4 finding — is <paramref name="canonical"/> one of the
    /// built-in spellings <see cref="Canonicalize(string)"/> produces? The
    /// binder used to answer this by asking whether every letter was upper
    /// case, which is false for every decorated form (<c>FLOAT[bits=32]</c>,
    /// <c>INT[bits=8][signed=true]</c>). Callers pass the head with array,
    /// pointer and nullable decorators already stripped.
    /// </summary>
    public static bool IsBuiltinCanonicalName(string canonical) =>
        ProvablyNonFunctionCanonicalNames.Contains(canonical);

    /// <summary>
    /// v0.15 E3 slice a, review round 1 (F2) — "is this type PROVABLY not a
    /// function type?", the conservative complement of
    /// <see cref="IsFunctionTypeName"/>.
    ///
    /// <para>Calor0405 (§3.5) says a row on a non-function-typed position is
    /// misplaced. It was implemented as <c>!IsFunctionTypeName(…)</c>, which is
    /// the wrong complement: that predicate is a LIST of known function-type
    /// spellings, so everything it has not heard of — an aliased delegate, a
    /// delegate declared in a <c>§CSHARP</c> block, a type parameter that
    /// resolves to a delegate — answered "not a function type" and drew a HARD
    /// ERROR on a legally-declared delegate. Measured on the frozen PP-E1 fixture
    /// <c>docs/design/spikes/effect-rows/after/A2.calr</c>, whose
    /// <c>RequestHandlerDelegate&lt;TResponse&gt;</c> is declared inside a
    /// <c>§CSHARP</c> block: 2× Calor0405, and PP-E1's row bars that code
    /// anywhere in a control compile.</para>
    ///
    /// <para>So the rule is inverted to fail OPEN. A row is misplaced only when
    /// the compiler can PROVE the position cannot carry one — a built-in scalar,
    /// <c>void</c>, an array, a tuple, or a pointer. An unknown
    /// NOMINAL is never Calor0405: the honest answer there is "I do not know what
    /// this is", and §4.3's whole discipline is that an unknown is not a
    /// verdict.</para>
    ///
    /// <para>Every case P6 pins — <c>i32</c>, <c>str</c>, <c>void</c> at all four
    /// positions — is a built-in and still reports.</para>
    /// </summary>
    public static bool IsProvablyNonFunctionType(string? typeName)
    {
        // No type at all is "nothing is known" and must stay silent.
        if (typeName is null) return false;

        // A type position the author left BLANK (`§FLD{:c:priv}`) is different:
        // there is no type for a row to attach to, so the row is provably
        // misplaced. This is the R2-A case PR #1102's review round 2 added, and
        // it must keep reporting rather than fall through the fail-open rule.
        if (typeName.Trim().Length == 0) return true;

        var trimmed = typeName.Trim().TrimEnd('?');
        if (trimmed.Length == 0) return false;
        if (AttributeHelper.TryUnwrapNullableAnnotation(trimmed, out var referent))
            return IsProvablyNonFunctionType(referent);

        // Arrays, pointers and tuples: shapes, not names, and none of them is a
        // delegate however the element type is spelled.
        if (trimmed.EndsWith("]", StringComparison.Ordinal)
            || trimmed.EndsWith("*", StringComparison.Ordinal)
            || trimmed.StartsWith("(", StringComparison.Ordinal))
        {
            return !trimmed.StartsWith("(", StringComparison.Ordinal) || trimmed.Contains(',');
        }

        var canonical = Canonicalize(trimmed);
        return ProvablyNonFunctionCanonicalNames.Contains(canonical);
    }

    /// <summary>
    /// v0.15 E3 slice a, review round 1 (F2) — the delegate names declared inside
    /// <c>§CSHARP</c> interop text. A <c>§CSHARP</c> block is opaque C#, but a
    /// <c>delegate</c> declaration in it introduces a real type that the rest of
    /// the module may then use as a parameter, field or return spelling — and
    /// once it does, that position IS function-typed and may carry a row.
    ///
    /// <para>Deliberately a textual scan and not a Roslyn parse: the block is
    /// preserved verbatim precisely because the compiler does not model it, and
    /// pulling Roslyn into the binder to read one identifier would be a far
    /// larger dependency than the problem. A missed name degrades to "unknown
    /// nominal", which after <see cref="IsProvablyNonFunctionType"/> is silent
    /// rather than wrong.</para>
    /// </summary>
    public static IEnumerable<string> DelegateNamesDeclaredInInteropText(string? csharpCode)
    {
        if (string.IsNullOrWhiteSpace(csharpCode)) yield break;

        foreach (System.Text.RegularExpressions.Match match in InteropDelegateDeclaration.Matches(csharpCode))
        {
            var name = match.Groups["name"].Value;
            if (name.Length > 0)
                yield return name;
        }
    }

    // `delegate <return type> <Name>[<type args>](` — the return type may itself
    // be generic (`Task<TResponse>`), so it is matched lazily and the NAME is the
    // last identifier before the parameter list.
    private static readonly System.Text.RegularExpressions.Regex InteropDelegateDeclaration =
        new(@"\bdelegate\s+[^;{}()]+?\b(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^<>()]*>)?\s*\(",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string CanonicalizeSignature(
        string typeName,
        IReadOnlyList<string> typeParameters)
    {
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < typeParameters.Count; index++)
            replacements.TryAdd(typeParameters[index], $"!{index}");
        return Canonicalize(ReplaceIdentifiers(typeName, replacements));
    }

    public static bool TryUnify(
        string parameterType,
        string argumentType,
        IReadOnlySet<string> typeParameters,
        IDictionary<string, string> substitutions)
    {
        return TryUnifyCanonical(
            Canonicalize(parameterType),
            Canonicalize(argumentType),
            typeParameters,
            substitutions);
    }

    public static string Substitute(string typeName, IReadOnlyDictionary<string, string> substitutions) =>
        Canonicalize(ReplaceIdentifiers(typeName, substitutions));

    internal static bool TryResolveNativeInstanceMemberType(
        ModuleNode module, string receiverType, string memberName, out string memberType)
    {
        memberType = "";
        var receiver = AttributeHelper.ToSurfaceSpelling(receiverType);
        if (AttributeHelper.TryUnwrapNullableAnnotation(receiver, out var referent))
            receiver = referent;
        if (receiver.EndsWith(']') || receiver.EndsWith('*'))
            return false;
        var declaration = ResolveNativeClass(module, receiver);
        if (declaration == null)
            return false;
        var members = declaration.Fields.Where(field => field.Name == memberName && !field.IsStatic)
            .Select(field => field.TypeName)
            .Concat(declaration.Properties.Where(property => property.Name == memberName
                && !property.IsStatic && property.Getter != null).Select(property => property.TypeName)).ToArray();
        if (members.Length != 1)
            return false;
        var arguments = TrySplitGeneric(receiver, out _, out var supplied) ? supplied : [];
        if (arguments.Count != declaration.TypeParameters.Count)
            return false;
        var substitutions = declaration.TypeParameters.Select((parameter, index) => (parameter.Name, arguments[index]))
            .ToDictionary(pair => pair.Name, pair => pair.Item2, StringComparer.Ordinal);
        memberType = SubstituteMember(AttributeHelper.ToSurfaceSpelling(members[0]));
        return true;

        string SubstituteMember(string type)
        {
            if (AttributeHelper.TryUnwrapNullableAnnotation(type, out var inner))
            {
                var substituted = SubstituteMember(inner);
                var parameter = declaration.TypeParameters.FirstOrDefault(parameter => parameter.Name == inner);
                // Unconstrained T? is an annotation, not Nullable<T> for a value-type argument.
                var annotatedValueParameter = parameter != null
                    && !parameter.Constraints.Any(constraint =>
                        constraint.Kind is TypeConstraintKind.Struct or TypeConstraintKind.Unmanaged)
                    && (IsBuiltinCanonicalName(Canonicalize(substituted))
                            && Canonicalize(substituted) is not ("STRING" or "OBJECT" or "VOID" or "NEVER")
                        || substituted is "char" or "CHAR"
                        || ResolveNativeClass(module, substituted) is { IsStruct: true });
                return annotatedValueParameter || AttributeHelper.TryUnwrapNullableAnnotation(substituted, out _)
                    ? substituted : substituted + "?";
            }
            if (TryStripPostfix(type, out var element, out var suffix))
                return SubstituteMember(element) + suffix;
            if (TrySplitGeneric(type, out var name, out var children))
                return $"{name}<{string.Join(",", children.Select(SubstituteMember))}>";
            return Substitute(type, substitutions);
        }
    }

    internal static ClassDefinitionNode? ResolveNativeClass(ModuleNode module, string typeName)
    {
        var lookup = ToLookupName(typeName);
        var declarations = Classes(module.Classes, null).ToArray();
        var candidates = declarations.Where(candidate => candidate.Name == lookup).ToArray();
        if (candidates.Length == 0 && !lookup.Contains('.'))
            candidates = declarations.Where(candidate =>
                ToLookupName(candidate.Declaration.Name, candidate.Declaration.TypeParameters.Count) == lookup).ToArray();
        return candidates.Length == 1 ? candidates[0].Declaration : null;

        IEnumerable<(ClassDefinitionNode Declaration, string Name)> Classes(
            IReadOnlyList<ClassDefinitionNode> classes, string? enclosing)
        {
            foreach (var cls in classes)
            {
                var prefix = enclosing ?? cls.NamespaceIdentity ?? module.NamespaceIdentity ?? module.Name;
                var name = ToLookupName(string.IsNullOrEmpty(prefix) ? cls.Name : $"{prefix}.{cls.Name}",
                    cls.TypeParameters.Count);
                yield return (cls, name);
                foreach (var nested in Classes(cls.NestedClasses, name))
                    yield return nested;
            }
        }
    }

    private static bool TryUnifyCanonical(
        string parameterType,
        string argumentType,
        IReadOnlySet<string> typeParameters,
        IDictionary<string, string> substitutions)
    {
        if (typeParameters.Contains(parameterType))
        {
            if (substitutions.TryGetValue(parameterType, out var existing))
                return string.Equals(existing, argumentType, StringComparison.Ordinal);

            substitutions[parameterType] = argumentType;
            return true;
        }

        if (string.Equals(parameterType, argumentType, StringComparison.Ordinal))
            return true;

        if (TryStripPostfix(parameterType, out var parameterElement, out var parameterPostfix)
            && TryStripPostfix(argumentType, out var argumentElement, out var argumentPostfix)
            && string.Equals(parameterPostfix, argumentPostfix, StringComparison.Ordinal))
        {
            return TryUnifyCanonical(
                Canonicalize(parameterElement),
                Canonicalize(argumentElement),
                typeParameters,
                substitutions);
        }

        if (!TrySplitGeneric(parameterType, out var parameterName, out var parameterArguments)
            || !TrySplitGeneric(argumentType, out var argumentName, out var argumentArguments)
            || !string.Equals(parameterName, argumentName, StringComparison.Ordinal)
            || parameterArguments.Count != argumentArguments.Count)
        {
            return false;
        }

        for (var index = 0; index < parameterArguments.Count; index++)
        {
            if (!TryUnifyCanonical(
                    Canonicalize(parameterArguments[index]),
                    Canonicalize(argumentArguments[index]),
                    typeParameters,
                    substitutions))
            {
                return false;
            }
        }

        return true;
    }

    private static string ReplaceIdentifiers(
        string typeName,
        IReadOnlyDictionary<string, string> replacements)
    {
        if (replacements.Count == 0)
            return typeName;

        var builder = new System.Text.StringBuilder(typeName.Length);
        for (var index = 0; index < typeName.Length;)
        {
            if (!char.IsLetter(typeName[index]) && typeName[index] != '_')
            {
                builder.Append(typeName[index++]);
                continue;
            }

            var start = index++;
            while (index < typeName.Length
                   && (char.IsLetterOrDigit(typeName[index]) || typeName[index] == '_'))
            {
                index++;
            }

            var identifier = typeName[start..index];
            builder.Append(replacements.TryGetValue(identifier, out var replacement)
                ? replacement
                : identifier);
        }

        return builder.ToString();
    }

    private static bool TryStripPostfix(string type, out string elementType, out string postfix)
    {
        if (type.EndsWith('*'))
        {
            elementType = type[..^1];
            postfix = "*";
            return true;
        }

        if (type.EndsWith("?", StringComparison.Ordinal))
        {
            elementType = type[..^1];
            postfix = "?";
            return true;
        }

        if (!type.EndsWith(']'))
        {
            elementType = string.Empty;
            postfix = string.Empty;
            return false;
        }

        var openBracket = type.LastIndexOf('[');
        if (openBracket <= 0)
        {
            elementType = string.Empty;
            postfix = string.Empty;
            return false;
        }

        var candidate = type[openBracket..];
        if (candidate[1..^1].Any(character => character != ','))
        {
            elementType = string.Empty;
            postfix = string.Empty;
            return false;
        }

        elementType = type[..openBracket];
        postfix = candidate;
        return true;
    }

    /// <summary>
    /// Splits <c>Func&lt;i32, str&gt;</c> into <c>Func</c> and <c>[i32, str]</c>,
    /// respecting nesting. <c>internal</c> since v0.15 E2 slice b so the binder
    /// can read a function type's arity off its declared spelling when building
    /// a rowed <c>FunctionBoundType</c>.
    /// </summary>
    internal static bool TrySplitGeneric(
        string type,
        out string genericName,
        out IReadOnlyList<string> arguments)
    {
        var open = type.IndexOf('<');
        if (open <= 0 || !type.EndsWith('>'))
        {
            genericName = string.Empty;
            arguments = Array.Empty<string>();
            return false;
        }

        var depth = 0;
        var start = open + 1;
        var result = new List<string>();
        for (var index = open + 1; index < type.Length - 1; index++)
        {
            switch (type[index])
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
                    if (depth < 0)
                    {
                        genericName = string.Empty;
                        arguments = Array.Empty<string>();
                        return false;
                    }
                    break;
                case ',' when depth == 0:
                    result.Add(type[start..index].Trim());
                    start = index + 1;
                    break;
            }
        }

        if (depth != 0)
        {
            genericName = string.Empty;
            arguments = Array.Empty<string>();
            return false;
        }

        result.Add(type[start..^1].Trim());
        genericName = type[..open].Trim();
        arguments = result;
        return true;
    }

    /// <summary>
    /// Maps common short type names to fully-qualified names for manifest resolution.
    /// Used by both ParseCallTarget (in EffectInferrer) and ParseCallTargetForChain.
    /// </summary>
    /// <remarks>
    /// v0.15 E1 slice 2b — moved here from <c>Effects/EffectEnforcementPass.cs</c>.
    /// The binder needs this expansion (a short BCL receiver spelling such as
    /// <c>Random</c> must reach <c>System.Random</c>) and <c>Binding/</c> is not
    /// allowed to reference <c>Effects/</c>; the pass keeps an internal forwarder
    /// so its own call sites are unchanged. Pure string function, no state.
    /// </remarks>
    public static string MapShortTypeNameToFullName(string shortName)
    {
        if (string.IsNullOrWhiteSpace(shortName))
            return shortName;
        if (AttributeHelper.TryUnwrapNullableAnnotation(shortName, out var referent))
        {
            var canonical = Canonicalize(referent);
            var mapped = MapShortTypeNameToFullName(referent);
            var knownValue = IsBuiltinCanonicalName(canonical)
                && canonical is not ("STRING" or "OBJECT" or "VOID" or "NEVER");
            return knownValue || canonical is "char" or "CHAR"
                || NullableValueMetadataNames.Contains(mapped)
                    ? "System.Nullable`1"
                    : mapped;
        }
        // Normalize declared generic collection types ("List<i32>") to their
        // manifest identities so typed receivers resolve to the correct entries
        // (e.g. List`1.Add = mut) instead of hitting the unknown-call chain.
        var genericIdx = shortName.IndexOf('<');
        if (genericIdx > 0 && shortName.EndsWith('>'))
        {
            var baseName = shortName[..genericIdx];
            var mapped = baseName switch
            {
                "List" or "System.Collections.Generic.List" =>
                    "System.Collections.Generic.List`1",
                "Dictionary" or "Dict" or "System.Collections.Generic.Dictionary" =>
                    "System.Collections.Generic.Dictionary`2",
                "SortedDictionary" or "System.Collections.Generic.SortedDictionary" =>
                    "System.Collections.Generic.SortedDictionary`2",
                "ConcurrentDictionary" or "System.Collections.Concurrent.ConcurrentDictionary" =>
                    "System.Collections.Concurrent.ConcurrentDictionary`2",
                "HashSet" or "Set" or "System.Collections.Generic.HashSet" =>
                    "System.Collections.Generic.HashSet`1",
                "Task" or "System.Threading.Tasks.Task" =>
                    "System.Threading.Tasks.Task`1",
                "ValueTask" or "System.Threading.Tasks.ValueTask" =>
                    "System.Threading.Tasks.ValueTask`1",
                _ => null
            };
            if (mapped != null)
                return mapped;
        }

        return MapKnownShortTypeName(shortName);
    }

    private static readonly FrozenSet<string> NullableValueMetadataNames = new[]
    {
        "System.Boolean", "System.Char", "System.SByte", "System.Byte",
        "System.Int16", "System.UInt16", "System.Int32", "System.UInt32",
        "System.Int64", "System.UInt64", "System.Single", "System.Double",
        "System.Decimal", "System.IntPtr", "System.UIntPtr", "System.DateTime",
        "System.DateTimeOffset", "System.DateOnly", "System.TimeOnly",
        "System.TimeSpan", "System.Guid"
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static bool IsKnownValueMetadataName(string name) => NullableValueMetadataNames.Contains(name);

    private static string MapKnownShortTypeName(string shortName) => shortName switch
    {
        // BCL types
        "Console" => "System.Console",
        // Generic collections referenced by bare name (e.g. §NEW{List<i32>}
        // stores TypeName "List" with separate type arguments)
        "List" => "System.Collections.Generic.List`1",
        "System.Collections.Generic.List" => "System.Collections.Generic.List`1",
        "Dictionary" => "System.Collections.Generic.Dictionary`2",
        "Dict" => "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.Dictionary" => "System.Collections.Generic.Dictionary`2",
        "SortedDictionary" => "System.Collections.Generic.SortedDictionary`2",
        "System.Collections.Generic.SortedDictionary" => "System.Collections.Generic.SortedDictionary`2",
        "ConcurrentDictionary" => "System.Collections.Concurrent.ConcurrentDictionary`2",
        "System.Collections.Concurrent.ConcurrentDictionary" => "System.Collections.Concurrent.ConcurrentDictionary`2",
        "HashSet" => "System.Collections.Generic.HashSet`1",
        "Set" => "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.HashSet" => "System.Collections.Generic.HashSet`1",
        "File" => "System.IO.File",
        "Directory" => "System.IO.Directory",
        "Path" => "System.IO.Path",
        "StreamReader" => "System.IO.StreamReader",
        "StreamWriter" => "System.IO.StreamWriter",
        "FileStream" => "System.IO.FileStream",
        "BinaryReader" => "System.IO.BinaryReader",
        "BinaryWriter" => "System.IO.BinaryWriter",
        "Random" => "System.Random",
        "DateTime" => "System.DateTime",
        "Environment" => "System.Environment",
        "Process" => "System.Diagnostics.Process",
        "HttpClient" => "System.Net.Http.HttpClient",
        "Math" => "System.Math",
        "Guid" => "System.Guid",
        "Enumerable" => "System.Linq.Enumerable",
        "str" => "System.String",
        "string" => "System.String",
        "STRING" => "System.String",
        "String" => "System.String",
        "char" or "CHAR" or "Char" => "System.Char",
        "byte" or "u8" or "BYTE" or "Byte" or "INT[bits=8][signed=false]" => "System.Byte",
        // #1944: metadata lookup needs the CLR name; a C# keyword does not resolve.
        "sbyte" or "i8" or "SByte" or "INT[bits=8][signed=true]" => "System.SByte",
        "short" or "i16" or "Int16" or "INT[bits=16][signed=true]" => "System.Int16",
        "ushort" or "u16" or "UInt16" or "INT[bits=16][signed=false]" => "System.UInt16",
        "i32" => "System.Int32",
        "int" => "System.Int32",
        "INT" => "System.Int32",
        "Int32" => "System.Int32",
        "uint" or "u32" or "UINT" or "UInt32" => "System.UInt32",
        "i64" => "System.Int64",
        "long" => "System.Int64",
        "LONG" => "System.Int64",
        "Int64" => "System.Int64",
        "ulong" or "u64" or "ULONG" or "UInt64" => "System.UInt64",
        "float" or "FLOAT[bits=32]" => "System.Single",
        "f64" => "System.Double",
        "double" => "System.Double",
        "FLOAT" => "System.Double",
        "Double" => "System.Double",
        "bool" => "System.Boolean",
        "BOOL" => "System.Boolean",
        "Boolean" => "System.Boolean",
        "Convert" => "System.Convert",
        "Array" => "System.Array",
        "StringBuilder" => "System.Text.StringBuilder",
        "Stopwatch" => "System.Diagnostics.Stopwatch",
        "Debug" => "System.Diagnostics.Debug",
        "Trace" => "System.Diagnostics.Trace",
        "Thread" => "System.Threading.Thread",
        "Task" => "System.Threading.Tasks.Task",
        "ValueTask" => "System.Threading.Tasks.ValueTask",
        "JsonSerializer" => "System.Text.Json.JsonSerializer",
        "JsonDocument" => "System.Text.Json.JsonDocument",
        "Regex" => "System.Text.RegularExpressions.Regex",
        "Exception" => "System.Exception",
        "ArgumentException" => "System.ArgumentException",
        "ArgumentNullException" => "System.ArgumentNullException",
        "ArgumentOutOfRangeException" => "System.ArgumentOutOfRangeException",
        "InvalidOperationException" => "System.InvalidOperationException",
        "NotSupportedException" => "System.NotSupportedException",
        "NotImplementedException" => "System.NotImplementedException",
        "IndexOutOfRangeException" => "System.IndexOutOfRangeException",
        "FormatException" => "System.FormatException",
        "ObjectDisposedException" => "System.ObjectDisposedException",
        // Microsoft.Extensions.Logging
        "ILogger" => "Microsoft.Extensions.Logging.ILogger",
        "LoggerExtensions" => "Microsoft.Extensions.Logging.LoggerExtensions",
        "ILoggerFactory" => "Microsoft.Extensions.Logging.ILoggerFactory",
        // Microsoft.Extensions.Configuration
        "IConfiguration" => "Microsoft.Extensions.Configuration.IConfiguration",
        "IConfigurationRoot" => "Microsoft.Extensions.Configuration.IConfigurationRoot",
        "IConfigurationSection" => "Microsoft.Extensions.Configuration.IConfigurationSection",
        "ConfigurationExtensions" => "Microsoft.Extensions.Configuration.ConfigurationExtensions",
        // Microsoft.Extensions.DependencyInjection
        "IServiceProvider" => "Microsoft.Extensions.DependencyInjection.IServiceProvider",
        "IServiceCollection" => "Microsoft.Extensions.DependencyInjection.IServiceCollection",
        "IServiceScopeFactory" => "Microsoft.Extensions.DependencyInjection.IServiceScopeFactory",
        // Microsoft.Extensions.Options
        "IOptions" => "Microsoft.Extensions.Options.IOptions`1",
        "IOptionsSnapshot" => "Microsoft.Extensions.Options.IOptionsSnapshot`1",
        "IOptionsMonitor" => "Microsoft.Extensions.Options.IOptionsMonitor`1",
        // Microsoft.Extensions.Hosting
        "IHost" => "Microsoft.Extensions.Hosting.IHost",
        "IHostBuilder" => "Microsoft.Extensions.Hosting.IHostBuilder",
        "IHostedService" => "Microsoft.Extensions.Hosting.IHostedService",
        // Microsoft.EntityFrameworkCore
        "DbContext" => "Microsoft.EntityFrameworkCore.DbContext",
        "DbSet" => "Microsoft.EntityFrameworkCore.DbSet`1",
        "DatabaseFacade" => "Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade",
        // Microsoft.AspNetCore
        "HttpContext" => "Microsoft.AspNetCore.Http.HttpContext",
        "HttpRequest" => "Microsoft.AspNetCore.Http.HttpRequest",
        "HttpResponse" => "Microsoft.AspNetCore.Http.HttpResponse",
        "ControllerBase" => "Microsoft.AspNetCore.Mvc.ControllerBase",
        "Results" => "Microsoft.AspNetCore.Http.Results",
        "TypedResults" => "Microsoft.AspNetCore.Http.TypedResults",
        // Serilog
        "Log" => "Serilog.Log",
        "SerilogLog" => "Serilog.Log",
        // Newtonsoft.Json
        "JsonConvert" => "Newtonsoft.Json.JsonConvert",
        "JObject" => "Newtonsoft.Json.Linq.JObject",
        "JArray" => "Newtonsoft.Json.Linq.JArray",
        "JToken" => "Newtonsoft.Json.Linq.JToken",
        // Dapper
        "SqlMapper" => "Dapper.SqlMapper",
        // MediatR
        "IMediator" => "MediatR.IMediator",
        "ISender" => "MediatR.ISender",
        "Mediator" => "MediatR.Mediator",
        // AutoMapper
        "IMapper" => "AutoMapper.IMapper",
        "Mapper" => "AutoMapper.Mapper",
        // FluentValidation
        "IValidator" => "FluentValidation.IValidator",
        // Polly
        "Policy" => "Polly.Policy",
        "ResiliencePipeline" => "Polly.ResiliencePipeline",
        _ => shortName
    };

    /// <summary>
    /// True when every dot-separated segment of <paramref name="receiver"/> is a
    /// capitalized identifier — the shape of a namespace/type reference written
    /// in source. Variables, fields, <c>this</c>, and member chains through them
    /// fail this test.
    ///
    /// <para>v0.15 E1 slice 2b — moved here from
    /// <c>Effects.ExternalCallCollector</c>, which is where the binder used to
    /// reach for it (PR #1095 review finding 10). The collector keeps an internal
    /// forwarder.</para>
    /// </summary>
    /// <summary>
    /// True when <paramref name="typeName"/> SPELLS a function type: one of the
    /// BCL delegate shapes, or a name <paramref name="isDeclaredDelegate"/>
    /// recognises as a <c>§DEL</c> declared in this compilation.
    ///
    /// <para>v0.15 E2 slice b — moved here from
    /// <c>EffectEnforcementPass.IsFunctionTypeName</c>, which keeps a
    /// forwarder. The binder needs the same predicate to answer §3.5's "can
    /// this position carry an effect row?" (Calor0405, pin P6), and
    /// <c>Binding/</c> may not reference <c>Effects/</c>. One list, two
    /// callers — a second copy would drift the moment either side learned a new
    /// shape.</para>
    ///
    /// <para>This is the STRING test. Structural function-typedness — a
    /// <c>FunctionBoundType</c>, or a nominal type whose declaration is a
    /// <c>§DEL</c> — is <c>EffectEnforcementPass.IsFunctionBoundType</c>, and
    /// is asked first wherever a bound type is in hand.</para>
    /// </summary>
    public static bool IsFunctionTypeName(
        string? typeName,
        Func<string, bool>? isDeclaredDelegate = null)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return false;
        var t = typeName.Trim();
        if (AttributeHelper.TryUnwrapNullableAnnotation(t, out var referent))
            t = referent;
        if (isDeclaredDelegate != null)
        {
            var open = t.IndexOf('<');
            var stripped = open > 0 ? t[..open] : t;
            if (stripped.Length > 0 && isDeclaredDelegate(stripped))
                return true;
        }
        return t.Equals("Action", StringComparison.Ordinal)
            || t.StartsWith("Action<", StringComparison.Ordinal)
            || t.StartsWith("Func<", StringComparison.Ordinal)
            || t.StartsWith("Predicate<", StringComparison.Ordinal)
            || t.StartsWith("Comparison<", StringComparison.Ordinal)
            || t.StartsWith("Converter<", StringComparison.Ordinal)
            || t.Equals("Delegate", StringComparison.Ordinal)
            || t.Equals("MulticastDelegate", StringComparison.Ordinal)
            || t.Equals("EventHandler", StringComparison.Ordinal)
            || t.StartsWith("EventHandler<", StringComparison.Ordinal);
    }

    public static bool IsTypeQualifiedReference(string receiver)
    {
        if (string.IsNullOrEmpty(receiver))
            return false;
        foreach (var segment in receiver.Split('.'))
        {
            if (segment.Length == 0 || !char.IsUpper(segment[0]))
                return false;
            for (var i = 1; i < segment.Length; i++)
            {
                if (!(char.IsLetterOrDigit(segment[i]) || segment[i] == '_' || segment[i] == '`'))
                    return false;
            }
        }
        return true;
    }
}

/// <summary>
/// Represents a symbol in the program (variable, function, etc.).
/// </summary>
public abstract class Symbol
{
    /// <summary>
    /// Stable, source-qualified identity used by analysis and language-server features.
    /// </summary>
    public SymbolId Id { get; }
    public string Name { get; }

    /// <summary>
    /// Exact identifier token span used for definition and rename edits.
    /// </summary>
    public TextSpan DeclarationSpan { get; }
    public TextSpan IdentifierSpan => DeclarationSpan;
    public TextSpan DefinitionSpan { get; }
    public ConditionalAlternative? ConditionalAlternative { get; }
    public string IdentityKey => Id.IsNone ? Name : Id.Value;

    protected Symbol(
        SymbolId id,
        string name,
        TextSpan declarationSpan,
        TextSpan? definitionSpan = null,
        ConditionalAlternative? conditionalAlternative = null)
    {
        Id = id;
        Name = name ?? throw new ArgumentNullException(nameof(name));
        DeclarationSpan = declarationSpan;
        DefinitionSpan = definitionSpan ?? declarationSpan;
        ConditionalAlternative = conditionalAlternative;
    }
}

// Summary edges refer to stable storage, while alternatives preserve the
// callable values observed at individual call sites.
internal sealed class CallableMutationSummary
{
    internal static readonly CallableMutationSummary Empty = new();
    internal IReadOnlyList<VariableSymbol> Mutations { get; init; } = [];
    internal IReadOnlyList<VariableSymbol> Dependencies { get; init; } = [];
    internal IReadOnlyList<CallableMutationSummary> Alternatives { get; init; } = [];
    internal IReadOnlyList<CallableMutationWrite> Writes { get; init; } = [];
}

internal sealed record CallableMutationWrite(
    VariableSymbol Storage,
    CallableMutationSummary Value,
    IReadOnlyList<VariableSymbol> ValueSources);

/// <summary>
/// Represents a variable symbol.
/// </summary>
public sealed class VariableSymbol : Symbol
{
    public string TypeName { get; }
    public bool IsMutable { get; }
    public bool IsParameter { get; }
    public bool IsField { get; }
    public bool IsProperty { get; }
    public bool IsStatic { get; }
    internal bool IsEnumMember { get; init; }
    internal EventDefinitionNode? EventDeclaration { get; init; }
    public ParameterModifier Modifier { get; }
    public ExpressionNode? DefaultValue { get; }
    public bool IsOptional => DefaultValue != null;
    public Visibility Visibility { get; }
    public string? DeclaringTypeName { get; }

    /// <summary>
    /// Declared scalar reference annotation, or the established annotation of
    /// an inferred reference initializer. Consumed by
    /// <see cref="BoundVariableExpression.Type"/> at subsequent reads.
    ///
    /// <para>Defaults to <see cref="BoundTypes.NullableAnnotation.Oblivious"/>
    /// so pre-existing symbol construction paths keep their conservative
    /// behavior. This annotation alone does not establish a resolved reference
    /// identity or a flow-sensitive non-null guarantee.</para>
    /// </summary>
    public BoundTypes.NullableAnnotation NullableAnnotation { get; }

    // Inferred references retain the producer's identity, which may not resolve
    // from its display spelling in the local's lexical namespace.
    internal BoundTypes.NominalBoundType? InferredReferenceType { get; init; }
    internal IReadOnlyList<BoundNamedValue>? AnonymousObjectMembers { get; set; }
    internal bool IsTypeInferred { get; init; }
    // Static type authority belongs to the declaration, not its current value.
    // Assignments cannot recover an unknown var type or erase a known object type.
    internal bool HasUnknownInferredType { get; set; }
    internal Microsoft.CodeAnalysis.IArrayTypeSymbol? MetadataArrayResultType { get; set; }
    internal BoundTypes.ArrayBoundType? MethodInputArrayType { get; set; }
    internal BoundTypes.GenericInstantiationBoundType? GenericNullabilityType { get; set; }
    internal VariableSymbol StorageIdentity { get; set; }

    /// <summary>
    /// #1550: an immutable <c>§B</c> binding. Calor refuses every write to it
    /// (<c>§ASSIGN</c>, compound assignment, increment/decrement, <c>ref</c>/<c>out</c>).
    /// Read through <see cref="StorageIdentity"/> so flow-narrowed copies agree.
    /// </summary>
    internal bool IsImmutableBinding { get; set; }

    /// <summary>
    /// #1550: a <c>§L</c> loop variable. The loop owns its updates, so the body
    /// may not write it. The symbol stays <see cref="IsMutable"/> because the
    /// loop itself advances it.
    /// </summary>
    internal bool IsLoopVariable { get; set; }

    /// <summary>
    /// A variable introduced by a pattern. The binder puts it in scope only where the
    /// pattern has matched, so every read that resolves to it sees an assigned value.
    /// </summary>
    internal bool IsPatternVariable { get; set; }

    /// <summary>
    /// v0.15 E2 slice b, design-doc §8.2 — the function type this variable
    /// denotes, when it denotes one AND an effect row is attached to it. Set for
    /// a rowed function-typed parameter, field or <c>§B</c>, and for a <c>§B</c>
    /// whose row is INFERRED from a function-typed initializer (§3.5).
    ///
    /// <para><c>null</c> for everything else, including a row-less
    /// <c>Func&lt;i32,i32&gt;</c> parameter — whose row is
    /// <see cref="BoundTypes.EffectRow.Unknown"/> by §3.5, and which E3 will
    /// widen this property to cover once it has a checking site to serve. Slice
    /// b deliberately does not build one for every function-typed position,
    /// because doing so would make <c>EffectEnforcementPass.IsFunctionBoundType</c>
    /// answer true where it answers false today and move Calor0418's
    /// behaviour on programs that have no rows at all.</para>
    ///
    /// <para><see cref="TypeName"/> is untouched, and the function type's
    /// <c>DisplayString</c> is the declared spelling, so nothing that reads
    /// either moves.</para>
    /// </summary>
    public BoundTypes.FunctionBoundType? FunctionType { get; }

    public VariableSymbol(
        SymbolId id,
        string name,
        string typeName,
        bool isMutable,
        bool isParameter = false,
        ParameterModifier modifier = ParameterModifier.None,
        TextSpan declarationSpan = default,
        ExpressionNode? defaultValue = null,
        Visibility visibility = Visibility.Public,
        string? declaringTypeName = null,
        bool isField = false,
        bool isProperty = false,
        bool isStatic = false,
        ConditionalAlternative? conditionalAlternative = null,
        BoundTypes.NullableAnnotation nullableAnnotation = BoundTypes.NullableAnnotation.Oblivious,
        BoundTypes.FunctionBoundType? functionType = null)
        : base(id, name, declarationSpan, conditionalAlternative: conditionalAlternative)
    {
        StorageIdentity = this;
        TypeName = typeName ?? throw new ArgumentNullException(nameof(typeName));
        IsMutable = isMutable;
        IsParameter = isParameter;
        IsField = isField;
        IsProperty = isProperty;
        IsStatic = isStatic;
        Modifier = modifier;
        DefaultValue = defaultValue;
        Visibility = visibility;
        DeclaringTypeName = declaringTypeName;
        NullableAnnotation = nullableAnnotation;
        FunctionType = functionType;
    }

    public VariableSymbol(
        string name,
        string typeName,
        bool isMutable,
        bool isParameter = false,
        ParameterModifier modifier = ParameterModifier.None)
        : this(SymbolId.None, name, typeName, isMutable, isParameter, modifier)
    {
    }
}

/// <summary>
/// Represents a function symbol.
/// </summary>
public sealed class FunctionSymbol : Symbol
{
    public string ReturnType { get; }
    /// <summary>The type a return statement produces, before an async carrier is applied.</summary>
    public string BodyReturnType { get; init; }

    /// <summary>
    /// v0.15 E2 slice b, design-doc §8.2 — the RETURN's function type when the
    /// declaration writes a row on it (<c>§O{Func&lt;i32&gt;} §E{cw}</c> or
    /// <c>-&gt; Func&lt;i32&gt; §E{cw}</c>, position 6). <c>null</c> otherwise;
    /// <see cref="ReturnType"/> is unchanged either way.
    /// </summary>
    public BoundTypes.FunctionBoundType? ReturnFunctionType { get; init; }
    public IReadOnlyList<VariableSymbol> Parameters { get; }
    public IReadOnlyList<string> TypeParameters { get; }
    public Visibility Visibility { get; }
    public string? ContainingTypeName { get; }
    public int GenericArity => TypeParameters.Count;

    public string SignatureKey => string.Join(
        "|",
        GenericArity,
        string.Join(
            ";",
            Parameters.Select(parameter =>
                $"{(int)parameter.Modifier}:{TypeIdentity.CanonicalizeSignature(parameter.TypeName, TypeParameters)}")));

    public string DisplaySignature
    {
        get
        {
            var generic = GenericArity == 0 || Name.EndsWith(">", StringComparison.Ordinal)
                ? string.Empty
                : $"<{string.Join(",", TypeParameters)}>";
            var parameters = string.Join(
                ", ",
                Parameters.Select(parameter =>
                    $"{FormatModifier(parameter.Modifier)}{parameter.TypeName}"));
            return $"{Name}{generic}({parameters})";
        }
    }

    public FunctionSymbol(
        SymbolId id,
        string name,
        string returnType,
        IReadOnlyList<VariableSymbol> parameters,
        IReadOnlyList<string>? typeParameters = null,
        TextSpan declarationSpan = default,
        Visibility visibility = Visibility.Public,
        string? containingTypeName = null,
        TextSpan? definitionSpan = null,
        ConditionalAlternative? conditionalAlternative = null)
        : base(id, name, declarationSpan, definitionSpan, conditionalAlternative)
    {
        ReturnType = returnType ?? throw new ArgumentNullException(nameof(returnType));
        BodyReturnType = returnType;
        Parameters = parameters?.ToArray() ?? throw new ArgumentNullException(nameof(parameters));
        TypeParameters = typeParameters?.ToArray() ?? Array.Empty<string>();
        Visibility = visibility;
        ContainingTypeName = containingTypeName;
    }

    public FunctionSymbol(
        string name,
        string returnType,
        IReadOnlyList<VariableSymbol> parameters,
        IReadOnlyList<string>? typeParameters = null)
        : this(SymbolId.None, name, returnType, parameters, typeParameters)
    {
    }

    private static string FormatModifier(ParameterModifier modifier)
    {
        var callModifier = modifier & (ParameterModifier.Ref | ParameterModifier.Out | ParameterModifier.In);
        return callModifier switch
        {
            ParameterModifier.Ref => "ref ",
            ParameterModifier.Out => "out ",
            ParameterModifier.In => "in ",
            _ when modifier.HasFlag(ParameterModifier.Params) => "params ",
            _ when modifier.HasFlag(ParameterModifier.This) => "this ",
            _ => string.Empty,
        };
    }
}

public readonly record struct ConditionalAlternative(string GroupId, int BranchIndex)
{
    public bool IsMutuallyExclusiveWith(ConditionalAlternative other) =>
        string.Equals(GroupId, other.GroupId, StringComparison.Ordinal)
        && BranchIndex != other.BranchIndex;
}

public sealed class TypeSymbol : Symbol
{
    public string QualifiedName { get; }
    public Visibility Visibility { get; }
    public bool IsReferenceType { get; init; }
    public bool IsRecord { get; init; }
    public bool IsEnum { get; init; }

    /// <summary>
    /// v0.15 E1 slice 2b — true for a type declared with <c>§DEL</c>. This is
    /// how a <see cref="BoundTypes.NominalBoundType"/> gets marked as
    /// delegate-typed, so consumers can answer "is this a function type?"
    /// structurally instead of prefix-matching <c>"Func&lt;"</c> on a type name
    /// (see <c>EffectEnforcementPass.IsFunctionBoundType</c>). Only reachable
    /// when the nominal type carries its <c>Declaration</c>; a receiver whose
    /// BoundType was built from a bare type string still falls back to the
    /// string test.
    /// </summary>
    public bool IsDelegate { get; }

    public TypeSymbol(
        SymbolId id,
        string name,
        string qualifiedName,
        Visibility visibility,
        TextSpan declarationSpan,
        TextSpan? definitionSpan = null,
        bool isDelegate = false)
        : base(id, name, declarationSpan, definitionSpan)
    {
        QualifiedName = qualifiedName ?? throw new ArgumentNullException(nameof(qualifiedName));
        Visibility = visibility;
        IsDelegate = isDelegate;
        IsReferenceType = isDelegate;
    }
}

public enum OverloadResolutionKind
{
    NotFound,
    Inaccessible,
    NoMatch,
    Ambiguous,
    Resolved,
    UnresolvedArguments,
}

/// <summary>An entry from the winning argument map, indexed in source evaluation order.</summary>
public sealed record ResolvedArgumentMapping(
    int ArgumentIndex,
    int ParameterIndex,
    string ParameterType,
    bool IsExpandedParams);

public sealed record ResolvedOverloadMatch(
    FunctionSymbol Function,
    string ReturnType,
    IReadOnlyList<ResolvedArgumentMapping> Arguments);

public sealed class OverloadResolutionResult
{
    public OverloadResolutionKind Kind { get; }
    public FunctionSymbol? Function { get; }
    public string? ResolvedReturnType { get; }
    public IReadOnlyList<FunctionSymbol> Candidates { get; }
    public IReadOnlyList<FunctionSymbol> Functions { get; }
    public IReadOnlyList<ResolvedOverloadMatch> Matches { get; }
    internal bool ReplacesNativeOverloadError { get; }
    internal bool HasOpaqueOverloads { get; private init; }
    /// <summary>
    /// 0.30: the choice rests on a comparison or an applicability check outside what this
    /// binder models (a user type, an interface, a later C# tie-breaker). The caller keeps it
    /// only when Roslyn's selection in the module's C# projection confirms it.
    /// </summary>
    internal bool NeedsConfirmation { get; private init; }

    internal OverloadResolutionResult RequiringConfirmation() =>
        new(Kind, Function, ResolvedReturnType, Candidates, Functions, Matches, ReplacesNativeOverloadError)
        {
            HasOpaqueOverloads = HasOpaqueOverloads,
            NeedsConfirmation = true
        };

    private OverloadResolutionResult(
        OverloadResolutionKind kind,
        FunctionSymbol? function,
        string? resolvedReturnType,
        IReadOnlyList<FunctionSymbol> candidates,
        IReadOnlyList<FunctionSymbol>? functions = null,
        IReadOnlyList<ResolvedOverloadMatch>? matches = null,
        bool replacesNativeOverloadError = false)
    {
        Kind = kind;
        Function = function;
        ResolvedReturnType = resolvedReturnType;
        Candidates = candidates;
        Functions = functions ?? Array.Empty<FunctionSymbol>();
        Matches = matches ?? Array.Empty<ResolvedOverloadMatch>();
        ReplacesNativeOverloadError = replacesNativeOverloadError;
    }

    internal OverloadResolutionResult WithReplacedNativeOverloadError() =>
        new(Kind, Function, ResolvedReturnType, Candidates, Functions, Matches,
            replacesNativeOverloadError: true);

    public static OverloadResolutionResult NotFound() =>
        new(OverloadResolutionKind.NotFound, null, null, Array.Empty<FunctionSymbol>());

    internal static OverloadResolutionResult UnresolvedArguments() =>
        new(OverloadResolutionKind.UnresolvedArguments, null, null, Array.Empty<FunctionSymbol>());

    internal static OverloadResolutionResult Opaque() =>
        new(OverloadResolutionKind.NotFound, null, null, Array.Empty<FunctionSymbol>())
        {
            HasOpaqueOverloads = true
        };

    public static OverloadResolutionResult Inaccessible(
        IReadOnlyList<FunctionSymbol> candidates) =>
        new(OverloadResolutionKind.Inaccessible, null, null, candidates);

    public static OverloadResolutionResult NoMatch(IReadOnlyList<FunctionSymbol> candidates) =>
        new(OverloadResolutionKind.NoMatch, null, null, candidates);

    public static OverloadResolutionResult Ambiguous(IReadOnlyList<FunctionSymbol> candidates) =>
        new(OverloadResolutionKind.Ambiguous, null, null, candidates);

    public static OverloadResolutionResult Resolved(FunctionSymbol function, string returnType) =>
        new(OverloadResolutionKind.Resolved, function, returnType, [function], [function]);

    public static OverloadResolutionResult Resolved(
        FunctionSymbol function,
        string returnType,
        IReadOnlyList<ResolvedArgumentMapping> arguments) =>
        new(OverloadResolutionKind.Resolved, function, returnType, [function], [function],
            [new ResolvedOverloadMatch(function, returnType, arguments)]);

    public static OverloadResolutionResult ResolvedAlternatives(
        IReadOnlyList<FunctionSymbol> functions,
        string returnType) => ResolvedAlternatives(functions, returnType, null);

    public static OverloadResolutionResult ResolvedAlternatives(
        IReadOnlyList<FunctionSymbol> functions,
        string returnType,
        IReadOnlyList<ResolvedOverloadMatch>? matches)
    {
        ArgumentNullException.ThrowIfNull(functions);
        if (functions.Count == 0)
            throw new ArgumentException("At least one resolved function is required.", nameof(functions));

        return new(
            OverloadResolutionKind.Resolved,
            functions[0],
            returnType,
            functions,
            functions,
            matches);
    }
}

/// <summary>
/// Represents a scope for variable and symbol resolution.
/// </summary>
public sealed class Scope
{
    private readonly Dictionary<string, Symbol> _symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Symbol>> _symbolAlternatives = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<FunctionSymbol>> _overloadSets = new(StringComparer.Ordinal);
    public Scope? Parent { get; }

    public Scope(Scope? parent = null)
    {
        Parent = parent;
    }

    public bool TryDeclare(Symbol symbol)
    {
        if (_symbols.TryGetValue(symbol.Name, out var existing))
        {
            var existingSymbols = _symbolAlternatives.TryGetValue(symbol.Name, out var alternatives)
                ? alternatives
                : [existing];
            if (existingSymbols.All(candidate => AreMutuallyExclusiveAlternatives(candidate, symbol)))
            {
                if (alternatives == null)
                {
                    alternatives = [existing];
                    _symbolAlternatives.Add(symbol.Name, alternatives);
                }
                alternatives.Add(symbol);
                return true;
            }

            return false;
        }

        _symbols[symbol.Name] = symbol;
        return true;
    }

    internal bool TryReplaceLocal(Symbol expected, Symbol replacement)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacement);
        if (!string.Equals(expected.Name, replacement.Name, StringComparison.Ordinal)
            || !_symbols.TryGetValue(expected.Name, out var current)
            || !ReferenceEquals(current, expected))
        {
            return false;
        }

        _symbols[expected.Name] = replacement;
        return true;
    }

    internal bool TryReplaceVisible(Symbol expected, Symbol replacement)
    {
        for (var scope = this; scope != null; scope = scope.Parent)
        {
            if (scope.TryReplaceLocal(expected, replacement))
                return true;
        }

        return false;
    }

    internal void ReplaceVisibleSymbols(
        string name,
        IReadOnlySet<VariableSymbol> expected,
        VariableSymbol replacement)
    {
        for (var scope = this; scope != null; scope = scope.Parent)
        {
            if (scope._symbols.TryGetValue(name, out var current)
                && current is VariableSymbol variable
                && expected.Contains(variable))
                scope._symbols[name] = replacement;
        }
    }

    internal IReadOnlyList<(Scope Scope, string Name, VariableSymbol Symbol)>
        CaptureVisibleVariableBindings()
    {
        var bindings = new List<(Scope, string, VariableSymbol)>();
        for (var scope = this; scope != null; scope = scope.Parent)
        {
            bindings.AddRange(scope._symbols
                .Where(pair => pair.Value is VariableSymbol)
                .Select(pair => (scope, pair.Key, (VariableSymbol)pair.Value)));
        }
        return bindings;
    }

    internal static void RestoreVisibleVariableBindings(
        IReadOnlyList<(Scope Scope, string Name, VariableSymbol Symbol)> bindings)
    {
        foreach (var binding in bindings)
            binding.Scope._symbols[binding.Name] = binding.Symbol;
    }

    public bool DeclareOverload(FunctionSymbol symbol) =>
        TryDeclareOverload(symbol.Name, symbol, out _);

    /// <summary>
    /// Declares a function under a lookup name. Duplicate signatures are rejected
    /// unless every same-signature declaration is in a different branch of the
    /// same conditional-compilation group.
    /// </summary>
    public bool TryDeclareOverload(
        string lookupName,
        FunctionSymbol symbol,
        out FunctionSymbol? duplicate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lookupName);
        ArgumentNullException.ThrowIfNull(symbol);
        duplicate = null;

        if (_symbols.TryGetValue(lookupName, out var existing) && existing is not FunctionSymbol)
            return false;

        if (!_overloadSets.TryGetValue(lookupName, out var overloads))
        {
            overloads = new List<FunctionSymbol>();
            _overloadSets[lookupName] = overloads;
        }

        duplicate = overloads.FirstOrDefault(candidate =>
            string.Equals(candidate.SignatureKey, symbol.SignatureKey, StringComparison.Ordinal)
            && !AreMutuallyExclusiveAlternatives(candidate, symbol));
        if (duplicate != null)
            return false;

        overloads.Add(symbol);
        _symbols.TryAdd(lookupName, symbol);
        return true;
    }

    public Symbol? Lookup(string name)
    {
        if (_symbols.TryGetValue(name, out var symbol))
        {
            return symbol;
        }

        return Parent?.Lookup(name);
    }

    public IReadOnlyList<Symbol> LookupAll(string name)
    {
        if (_symbolAlternatives.TryGetValue(name, out var alternatives))
            return alternatives;
        if (_symbols.TryGetValue(name, out var symbol))
            return [symbol];
        return Parent?.LookupAll(name) ?? Array.Empty<Symbol>();
    }

    public IReadOnlyList<Symbol> LookupAllLocal(string name)
    {
        if (_symbolAlternatives.TryGetValue(name, out var alternatives))
            return alternatives;
        return _symbols.TryGetValue(name, out var symbol)
            ? [symbol]
            : Array.Empty<Symbol>();
    }

    /// <summary>
    /// Compatibility lookup that returns a function only when exactly one overload
    /// has the requested arity. It never falls back to an incompatible declaration.
    /// </summary>
    public FunctionSymbol? LookupByArity(string name, int argCount)
    {
        if (_overloadSets.TryGetValue(name, out var overloads))
        {
            var matches = overloads.Where(function => function.Parameters.Count == argCount).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        if (_symbols.ContainsKey(name))
            return null;

        return Parent?.LookupByArity(name, argCount);
    }

    public OverloadResolutionResult ResolveOverload(
        string name,
        IReadOnlyList<string> argumentTypes,
        IReadOnlyList<string?>? argumentNames = null,
        IReadOnlyList<string?>? argumentModifiers = null,
        IReadOnlyList<string>? typeArguments = null,
        Func<string, string, int?>? implicitConversionCost = null) =>
        ResolveOverload(name, argumentTypes, argumentNames, argumentModifiers,
            typeArguments, implicitConversionCost, allowNullableStringCompatibility: false);

    public OverloadResolutionResult ResolveOverload(
        string name,
        IReadOnlyList<string> argumentTypes,
        IReadOnlyList<string?>? argumentNames,
        IReadOnlyList<string?>? argumentModifiers,
        IReadOnlyList<string>? typeArguments,
        Func<string, string, int?>? implicitConversionCost,
        bool allowNullableStringCompatibility,
        Func<string, string, bool>? isBetterNullConversionTarget = null,
        Func<FunctionSymbol, string, string>? resolveParameterType = null,
        Func<int, string, string, int?>? argumentConversionCost = null,
        Func<int, string, string, bool>? isBetterArgumentConversionTarget = null,
        Func<int, string, string, int?>? compareArgumentConversions = null,
        Func<int, string, bool>? requiresExactBetterness = null,
        Func<string, string, bool>? isConversionModeled = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(argumentTypes);

        if (!_overloadSets.TryGetValue(name, out var overloads))
        {
            if (_symbols.ContainsKey(name))
                return OverloadResolutionResult.NotFound();
            return Parent?.ResolveOverload(
                    name,
                    argumentTypes,
                    argumentNames,
                    argumentModifiers,
                    typeArguments,
                    implicitConversionCost,
                    allowNullableStringCompatibility,
                    isBetterNullConversionTarget,
                    resolveParameterType,
                    argumentConversionCost,
                    isBetterArgumentConversionTarget,
                    compareArgumentConversions,
                    requiresExactBetterness,
                    isConversionModeled)
                ?? OverloadResolutionResult.NotFound();
        }

        var applicable = new List<ApplicableOverload>();
        // A candidate rejected at a conversion this binder does not model (boxing to an
        // interface, a user-defined conversion, a user struct under `?`) may be applicable in C#.
        var possiblyApplicableElsewhere = false;
        foreach (var function in overloads)
        {
            if (TryMatch(
                    function,
                    argumentTypes,
                    argumentNames,
                    argumentModifiers,
                    typeArguments,
                    implicitConversionCost,
                    allowNullableStringCompatibility,
                    resolveParameterType,
                    argumentConversionCost,
                    out var resolvedReturnType,
                    out var score,
                    out var usesNullableStringCompatibility,
                    out var mappedArguments,
                    out var substitutedParameterTypes,
                    out var usesExpandedParams,
                    isConversionModeled,
                    out var unmodeledRejection))
            {
                applicable.Add(new ApplicableOverload(
                    function,
                    resolvedReturnType,
                    score,
                    usesNullableStringCompatibility,
                    mappedArguments,
                    substitutedParameterTypes,
                    usesExpandedParams));
            }
            else
            {
                possiblyApplicableElsewhere |= unmodeledRejection;
            }
        }

        if (applicable.Count == 0)
            return OverloadResolutionResult.NoMatch(overloads);

        var bestScore = applicable.Min(item => item.Score);
        var usesArgumentValueConversion = argumentConversionCost != null && implicitConversionCost != null
            && applicable.Any(candidate => candidate.Arguments.Any(argument =>
                implicitConversionCost(argument.ParameterType, argumentTypes[argument.ArgumentIndex]) is null
                && argumentConversionCost(
                    argument.ArgumentIndex, argument.ParameterType, argumentTypes[argument.ArgumentIndex]) is not null));
        // 0.30: C#'s better-function-member rule (§12.6.4.3) decides when the caller can compare
        // conversions argument by argument. A call that uses a nullable or constant conversion
        // must be decided by it: a summed cost would prefer `int?` (identity, lifted) over
        // `byte` (constant) for the literal 1, where C# picks `byte`. Such a call is resolved
        // exactly, or reported ambiguous exactly when C# reports it, or left opaque. Any other
        // call with several candidates is resolved exactly when every comparison is known, and
        // otherwise falls back to the rules below.
        var exactUndecided = false;
        if (compareArgumentConversions != null)
        {
            var exactRequired = requiresExactBetterness != null && applicable.Any(candidate =>
                candidate.Arguments.Any(argument =>
                    requiresExactBetterness(argument.ArgumentIndex, argument.ParameterType)));
            if (exactRequired || applicable.Count > 1)
            {
                var exact = ResolveExactOverload(applicable, argumentTypes.Count, compareArgumentConversions);
                if (exact.Winners is [var winner])
                {
                    var exactResult = OverloadResolutionResult.Resolved(winner.Function, winner.ReturnType, winner.Arguments);
                    return possiblyApplicableElsewhere ? exactResult.RequiringConfirmation() : exactResult;
                }
                if (exact.Winners.Count > 1)
                {
                    // One declaration per configuration: `#if` alternatives with one signature.
                    var returnTypes = exact.Winners.Select(item => TypeIdentity.Canonicalize(item.ReturnType))
                        .Distinct(StringComparer.Ordinal).ToArray();
                    var alternatives = OverloadResolutionResult.ResolvedAlternatives(
                        exact.Winners.Select(item => item.Function).ToArray(),
                        returnTypes.Length == 1 ? returnTypes[0] : "OBJECT",
                        exact.Winners.Select(item => new ResolvedOverloadMatch(item.Function, item.ReturnType, item.Arguments))
                            .ToArray());
                    return possiblyApplicableElsewhere ? alternatives.RequiringConfirmation() : alternatives;
                }
                if (exact.IsAmbiguous)
                    return OverloadResolutionResult.Ambiguous(applicable.Select(item => item.Function).ToArray());
                if (exactRequired)
                    return OverloadResolutionResult.Opaque();
                exactUndecided = true;
            }
        }

        // The rules below sum conversion costs, which is not C#'s rule. Their choice among
        // several candidates whose comparison is unknown, or any choice while a rejected
        // candidate may apply in C#, stands only when Roslyn confirms it.
        var legacy = ResolveByCost();
        return (exactUndecided || possiblyApplicableElsewhere) && isConversionModeled != null
            && legacy.Kind == OverloadResolutionKind.Resolved
                ? legacy.RequiringConfirmation()
                : legacy;

        OverloadResolutionResult ResolveByCost()
        {
            // A new literal conversion can introduce crossed preferences that a summed score hides.
            var best = usesArgumentValueConversion
                ? applicable.ToArray()
                : applicable.Where(item => item.Score == bestScore).ToArray();
            if (best.Length == 1)
                return OverloadResolutionResult.Resolved(best[0].Function, best[0].ReturnType, best[0].Arguments);

            if (isBetterArgumentConversionTarget != null
                || isBetterNullConversionTarget != null
                && argumentTypes.Any(type => string.Equals(
                    TypeIdentity.Canonicalize(type), "NULL", StringComparison.Ordinal)))
            {
                var undominated = best
                    .Where(candidate => !best.Any(other =>
                        !ReferenceEquals(candidate.Function, other.Function)
                        && IsBetterConversionCandidate(
                            other,
                            candidate,
                            argumentTypes.Count,
                            IsBetterArgumentTarget)))
                    .ToArray();
                if (undominated.Length != 0 && undominated.Length < best.Length)
                {
                    best = undominated;
                    if (best.Length == 1)
                    {
                        return OverloadResolutionResult.Resolved(
                            best[0].Function,
                            best[0].ReturnType,
                            best[0].Arguments);
                    }
                }
            }

            if (usesArgumentValueConversion)
            {
                best = best.Where(candidate => !best.Any(other => other.Score < candidate.Score
                    && candidate.Arguments.Select(argument => TypeIdentity.Canonicalize(argument.ParameterType))
                        .SequenceEqual(other.Arguments.Select(argument =>
                            TypeIdentity.Canonicalize(argument.ParameterType))))).ToArray();
                if (best.Length == 1)
                    return OverloadResolutionResult.Resolved(best[0].Function, best[0].ReturnType, best[0].Arguments);
            }

            best = best.Where(candidate => candidate.Function.GenericArity == 0
                || !best.Any(other => other.Function.GenericArity == 0
                    && HaveEquivalentParameterShapes(other, candidate))).ToArray();
            if (best.Length == 1)
                return OverloadResolutionResult.Resolved(best[0].Function, best[0].ReturnType, best[0].Arguments);

            var concreteNullableStringGroups = best
                .Where(item => item.UsesNullableStringCompatibility && item.Function.GenericArity == 0)
                .GroupBy(item => item.Function.SignatureKey, StringComparer.Ordinal)
                .Where(group =>
                {
                    var candidates = group.Select(item => item.Function).ToArray();
                    return candidates
                        .Skip(1)
                        .All(candidate => candidates
                            .Where(other => !ReferenceEquals(other, candidate))
                            .All(other => AreMutuallyExclusiveAlternatives(candidate, other)));
                })
                .Select(group => group.ToArray())
                .ToArray();
            if (concreteNullableStringGroups.Length == 1)
            {
                var selected = concreteNullableStringGroups[0];
                var selectedFunctions = selected.Select(item => item.Function).ToHashSet();
                if (best.Where(item => !selectedFunctions.Contains(item.Function))
                    .All(item => item.Function.GenericArity > 0))
                {
                    if (selected.Length == 1)
                    {
                        return OverloadResolutionResult.Resolved(
                            selected[0].Function,
                            selected[0].ReturnType,
                            selected[0].Arguments);
                    }

                    var alternativeReturnTypes = selected
                        .Select(item => TypeIdentity.Canonicalize(item.ReturnType))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    return OverloadResolutionResult.ResolvedAlternatives(
                        selected.Select(item => item.Function).ToArray(),
                        alternativeReturnTypes.Length == 1
                            ? alternativeReturnTypes[0]
                            : "OBJECT",
                        selected.Select(item =>
                                new ResolvedOverloadMatch(item.Function, item.ReturnType, item.Arguments))
                            .ToArray());
                }
            }

            var bestFunctions = best.Select(item => item.Function).ToArray();
            if (bestFunctions
                .Skip(1)
                .All(candidate =>
                    string.Equals(
                        candidate.SignatureKey,
                        bestFunctions[0].SignatureKey,
                        StringComparison.Ordinal)
                    && bestFunctions
                        .Where(other => !ReferenceEquals(other, candidate))
                        .All(other => AreMutuallyExclusiveAlternatives(candidate, other))))
            {
                var alternativeReturnTypes = best
                    .Select(item => TypeIdentity.Canonicalize(item.ReturnType))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                return OverloadResolutionResult.ResolvedAlternatives(
                    bestFunctions,
                    alternativeReturnTypes.Length == 1
                        ? alternativeReturnTypes[0]
                        : "OBJECT",
                    best.Select(item => new ResolvedOverloadMatch(item.Function, item.ReturnType, item.Arguments))
                        .ToArray());
            }

            return OverloadResolutionResult.Ambiguous(bestFunctions);
        }

        bool IsBetterArgumentTarget(int index, string candidateType, string otherType)
        {
            if (TypeIdentity.Canonicalize(argumentTypes[index]) == "NULL")
                return isBetterNullConversionTarget?.Invoke(candidateType, otherType) == true;
            if (isBetterArgumentConversionTarget?.Invoke(index, candidateType, otherType) == true)
                return true;
            if (!usesArgumentValueConversion
                || isBetterArgumentConversionTarget?.Invoke(index, otherType, candidateType) == true)
                return false;

            var candidateCost = argumentConversionCost?.Invoke(index, candidateType, argumentTypes[index]);
            var otherCost = argumentConversionCost?.Invoke(index, otherType, argumentTypes[index]);
            return candidateCost is { } cost && otherCost is { } alternativeCost && cost < alternativeCost;
        }
    }

    /// <summary>
    /// C#'s better function member: the winner is better than every other applicable
    /// candidate, where P is better than Q when no argument converts worse to P than to Q and
    /// at least one converts better. <paramref name="compare"/> answers +1 (better), -1
    /// (worse), 0 (neither) or null (unknown) per argument. Candidates with equivalent
    /// parameter types go through C#'s first tie-breakers. With no winner the call is
    /// ambiguous only when no candidate's status was left unknown.
    /// </summary>
    private static (IReadOnlyList<ApplicableOverload> Winners, bool IsAmbiguous) ResolveExactOverload(
        IReadOnlyList<ApplicableOverload> applicable, int argumentCount, Func<int, string, string, int?> compare)
    {
        bool? Better(ApplicableOverload candidate, ApplicableOverload other)
        {
            var anyBetter = false;
            var anyUnknown = false;
            var equivalent = true;
            for (var index = 0; index < argumentCount; index++)
            {
                var candidateType = candidate.Arguments[index].ParameterType;
                var otherType = other.Arguments[index].ParameterType;
                if (TypeIdentity.Canonicalize(candidateType) == TypeIdentity.Canonicalize(otherType))
                    continue;
                equivalent = false;
                var result = compare(index, candidateType, otherType);
                if (result is null)
                    anyUnknown = true;
                else if (result < 0)
                    return false;
                else if (result > 0)
                    anyBetter = true;
            }
            if (!equivalent)
                return anyUnknown ? null : anyBetter;
            // Equivalent parameter types: C#'s first tie-breakers. A non-generic member is
            // better than a generic one, normal form better than expanded `params`, and a call
            // that supplies every parameter better than one that relies on a default. Later
            // tie-breakers (more specific types, ref kinds) are not modeled: unknown.
            if ((candidate.Function.GenericArity == 0) != (other.Function.GenericArity == 0))
                return candidate.Function.GenericArity == 0;
            if (candidate.UsesExpandedParams != other.UsesExpandedParams)
                return !candidate.UsesExpandedParams;
            if (!candidate.UsesExpandedParams && OmitsDefault(candidate) != OmitsDefault(other))
                return !OmitsDefault(candidate);
            return null;
        }

        static bool OmitsDefault(ApplicableOverload overload) =>
            overload.Function.Parameters.Count
                > overload.Arguments.Select(argument => argument.ParameterIndex).Distinct().Count();

        if (applicable.Any(candidate => candidate.Arguments.Count != argumentCount
                || candidate.Arguments.Select((argument, index) => argument.ArgumentIndex != index).Any(moved => moved)))
            return ([], false);

        // `#if` alternatives with one signature are one candidate: only one exists in any
        // configuration, so they never compete with each other.
        bool Alternatives(ApplicableOverload left, ApplicableOverload right) =>
            AreMutuallyExclusiveAlternatives(left.Function, right.Function)
            && left.Arguments.Count == right.Arguments.Count
            && left.Arguments.Zip(right.Arguments).All(pair =>
                TypeIdentity.Canonicalize(pair.First.ParameterType) == TypeIdentity.Canonicalize(pair.Second.ParameterType));

        var winners = new List<ApplicableOverload>();
        var anyUndecided = false;
        foreach (var candidate in applicable)
        {
            var status = (bool?)true;
            foreach (var other in applicable)
            {
                if (ReferenceEquals(candidate, other) || Alternatives(candidate, other))
                    continue;
                var better = Better(candidate, other);
                if (better == false)
                {
                    status = false;
                    break;
                }
                if (better is null)
                    status = null;
            }
            if (status == true)
                winners.Add(candidate);
            else if (status is null)
                anyUndecided = true;
        }

        if (winners.Count == 1 || winners.Count > 1
            && winners.All(left => winners.All(right => ReferenceEquals(left, right) || Alternatives(left, right))))
            return (winners, false);
        if (winners.Count > 1)
            return ([], false);
        // No winner and every comparison known: C# reports the call ambiguous too (a pair whose
        // comparison is unknown would need to be the winner's, and none could win anyway).
        return ([], !anyUndecided);
    }

    private sealed record ApplicableOverload(
        FunctionSymbol Function,
        string ReturnType,
        int Score,
        bool UsesNullableStringCompatibility,
        IReadOnlyList<ResolvedArgumentMapping> Arguments,
        IReadOnlyList<string> ParameterTypes,
        bool UsesExpandedParams);

    private static bool HaveEquivalentParameterShapes(
        ApplicableOverload left,
        ApplicableOverload right)
    {
        if (left.UsesExpandedParams != right.UsesExpandedParams
            || !left.ParameterTypes.SequenceEqual(right.ParameterTypes, StringComparer.Ordinal))
            return false;

        const ParameterModifier byReference = ParameterModifier.Ref | ParameterModifier.Out | ParameterModifier.In;
        if (!left.Function.Parameters.Select(parameter => parameter.Modifier & byReference)
            .SequenceEqual(right.Function.Parameters.Select(parameter => parameter.Modifier & byReference)))
            return false;

        return left.Arguments.Zip(right.Arguments).All(pair =>
            pair.First.IsExpandedParams == pair.Second.IsExpandedParams
            && string.Equals(
                TypeIdentity.Canonicalize(pair.First.ParameterType),
                TypeIdentity.Canonicalize(pair.Second.ParameterType),
                StringComparison.Ordinal));
    }

    private static bool IsBetterConversionCandidate(
        ApplicableOverload candidate,
        ApplicableOverload other,
        int argumentCount,
        Func<int, string, string, bool> isBetterConversionTarget)
    {
        var strictlyBetter = false;
        for (var argumentIndex = 0; argumentIndex < argumentCount; argumentIndex++)
        {
            var candidateType = candidate.Arguments[argumentIndex].ParameterType;
            var otherType = other.Arguments[argumentIndex].ParameterType;
            if (string.Equals(
                    TypeIdentity.Canonicalize(candidateType),
                    TypeIdentity.Canonicalize(otherType),
                    StringComparison.Ordinal))
                continue;
            if (!isBetterConversionTarget(argumentIndex, candidateType, otherType))
                return false;
            strictlyBetter = true;
        }

        return strictlyBetter;
    }

    public IReadOnlyList<FunctionSymbol> GetOverloads(string name)
    {
        if (_overloadSets.TryGetValue(name, out var overloads))
            return overloads;
        if (_symbols.ContainsKey(name))
            return Array.Empty<FunctionSymbol>();
        return Parent?.GetOverloads(name) ?? Array.Empty<FunctionSymbol>();
    }

    public bool TryLookup(string name, out Symbol? symbol)
    {
        symbol = Lookup(name);
        return symbol != null;
    }

    public Symbol? LookupLocal(string name)
    {
        return _symbols.TryGetValue(name, out var symbol) ? symbol : null;
    }

    public IEnumerable<Symbol> GetDeclaredSymbols()
    {
        foreach (var (name, symbol) in _symbols)
        {
            if (_symbolAlternatives.TryGetValue(name, out var alternatives))
            {
                foreach (var alternative in alternatives)
                    yield return alternative;
            }
            else
            {
                yield return symbol;
            }
        }
    }

    public Scope CreateChild()
    {
        return new Scope(this);
    }

    private static bool AreMutuallyExclusiveAlternatives(
        Symbol left,
        Symbol right) =>
        left.ConditionalAlternative is { } leftAlternative
        && right.ConditionalAlternative is { } rightAlternative
        && leftAlternative.IsMutuallyExclusiveWith(rightAlternative);

    /// <summary>
    /// Gets all symbols visible from this scope (including parent scopes).
    /// </summary>
    public IEnumerable<Symbol> GetAllVisibleSymbols()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var current = this;
        while (current != null)
        {
            foreach (var symbol in current._symbols)
            {
                if (seen.Add(symbol.Key))
                {
                    yield return symbol.Value;
                }
            }
            current = current.Parent;
        }
    }

    /// <summary>
    /// Finds the most similar symbol name using Levenshtein distance.
    /// Returns null if no sufficiently similar name is found.
    /// </summary>
    public string? FindSimilarName(string name, int maxDistance = 2)
    {
        string? bestMatch = null;
        var bestDistance = int.MaxValue;

        foreach (var symbol in GetAllVisibleSymbols())
        {
            var distance = LevenshteinDistance(name, symbol.Name);
            if (distance <= maxDistance && distance < bestDistance)
            {
                bestDistance = distance;
                bestMatch = symbol.Name;
            }
        }

        return bestMatch;
    }

    private static bool TryMatch(
        FunctionSymbol function,
        IReadOnlyList<string> argumentTypes,
        IReadOnlyList<string?>? argumentNames,
        IReadOnlyList<string?>? argumentModifiers,
        IReadOnlyList<string>? typeArguments,
        Func<string, string, int?>? implicitConversionCost,
        bool allowNullableStringCompatibility,
        Func<FunctionSymbol, string, string>? resolveParameterType,
        Func<int, string, string, int?>? argumentConversionCost,
        out string resolvedReturnType,
        out int score,
        out bool usesNullableStringCompatibility,
        out IReadOnlyList<ResolvedArgumentMapping> mappedArguments,
        out IReadOnlyList<string> substitutedParameterTypes,
        out bool usesExpandedParams,
        Func<string, string, bool>? isConversionModeled,
        out bool unmodeledRejection)
    {
        unmodeledRejection = false;
        resolvedReturnType = function.ReturnType;
        score = int.MaxValue;
        usesNullableStringCompatibility = false;
        mappedArguments = Array.Empty<ResolvedArgumentMapping>();
        substitutedParameterTypes = Array.Empty<string>();
        usesExpandedParams = false;

        if (typeArguments != null && function.GenericArity != typeArguments.Count)
            return false;
        if (typeArguments == null && function.GenericArity == 0)
        {
            // Non-generic candidate; no substitutions are needed.
        }

        var typeParameterSet = function.TypeParameters.ToHashSet(StringComparer.Ordinal);
        foreach (var mapping in MapArguments(function, argumentTypes.Count, argumentNames))
        {
            var substitutions = new Dictionary<string, string>(StringComparer.Ordinal);
            if (typeArguments != null)
            {
                for (var index = 0; index < typeArguments.Count; index++)
                    substitutions[function.TypeParameters[index]] = TypeIdentity.Canonicalize(typeArguments[index]);
            }

            var matches = true;
            var conversionScore = 0;
            var mappingUsesNullableStringCompatibility = false;
            var parameterTypes = new string[argumentTypes.Count];
            for (var argumentIndex = 0; argumentIndex < argumentTypes.Count; argumentIndex++)
            {
                var parameter = function.Parameters[mapping.ParameterMap[argumentIndex]];
                if (!ModifiersMatch(parameter.Modifier, GetArgumentModifier(argumentModifiers, argumentIndex)))
                {
                    matches = false;
                    break;
                }

                var parameterType = mapping.ExpandedParams[argumentIndex]
                    ? GetParamsElementType(parameter.TypeName)
                    : parameter.TypeName;
                if (parameterType == null)
                {
                    matches = false;
                    break;
                }
                parameterType = resolveParameterType?.Invoke(function, parameterType) ?? parameterType;
                parameterTypes[argumentIndex] = parameterType;

                if (TypeIdentity.TryUnify(
                        parameterType,
                        argumentTypes[argumentIndex],
                        typeParameterSet,
                        substitutions))
                {
                    continue;
                }

                if (allowNullableStringCompatibility
                    && (parameter.Modifier & (ParameterModifier.Ref | ParameterModifier.Out | ParameterModifier.In)) == 0
                    && !typeParameterSet.Contains(parameterType)
                    && HasNullableStringAnnotationDifference(parameterType, argumentTypes[argumentIndex]))
                {
                    mappingUsesNullableStringCompatibility = true;
                    continue;
                }

                var resolvedParameterType = substitutions.Count == 0
                    ? parameterType
                    : TypeIdentity.Substitute(parameterType, substitutions);
                var conversionCost = argumentConversionCost != null
                    && (parameter.Modifier & (ParameterModifier.Ref | ParameterModifier.Out | ParameterModifier.In)) == 0
                        ? argumentConversionCost(argumentIndex, resolvedParameterType, argumentTypes[argumentIndex])
                        : implicitConversionCost?.Invoke(resolvedParameterType, argumentTypes[argumentIndex]);
                if (conversionCost == null)
                {
                    // Rejected at a conversion this binder may not model: C# might accept it.
                    unmodeledRejection |= isConversionModeled != null
                        && !isConversionModeled(resolvedParameterType, argumentTypes[argumentIndex]);
                    matches = false;
                    break;
                }

                conversionScore += conversionCost.Value;
            }

            if (matches && function.TypeParameters.Any(typeParameter => !substitutions.ContainsKey(typeParameter)))
            {
                // Type inference this binder did not complete is not a C# rejection.
                unmodeledRejection |= isConversionModeled != null;
                continue;
            }
            if (!matches)
                continue;

            score =
                (mapping.UsesExpandedParams ? 200 : 0)
                + mapping.OmittedOptionalCount * 10
                + conversionScore;
            usesNullableStringCompatibility = mappingUsesNullableStringCompatibility;
            usesExpandedParams = mapping.UsesExpandedParams;
            substitutedParameterTypes = function.Parameters
                .Select(parameter => TypeIdentity.Substitute(parameter.TypeName, substitutions))
                .ToArray();
            resolvedReturnType = substitutions.Count == 0
                ? function.ReturnType
                : TypeIdentity.Substitute(function.ReturnType, substitutions);
            mappedArguments = mapping.ParameterMap.Select((parameterIndex, argumentIndex) =>
                new ResolvedArgumentMapping(
                    argumentIndex,
                    parameterIndex,
                    substitutions.Count == 0
                        ? parameterTypes[argumentIndex]
                        : TypeIdentity.Substitute(parameterTypes[argumentIndex], substitutions),
                    mapping.ExpandedParams[argumentIndex])).ToArray();
            // MapArguments yields normal form first; expansion is only applicable
            // when the declaration cannot accept this call in normal form.
            return true;
        }

        return false;
    }

    internal static bool HasNullableStringAnnotationDifference(string parameterType, string argumentType)
    {
        var parameter = TypeIdentity.Canonicalize(parameterType);
        var argument = TypeIdentity.Canonicalize(argumentType);
        if ((parameter == "STRING" && argument == "STRING?")
            || (parameter == "STRING?" && argument == "STRING"))
            return true;

        while (AttributeHelper.TryUnwrapNullableAnnotation(parameterType, out var parameterReferent))
            parameterType = parameterReferent;
        while (AttributeHelper.TryUnwrapNullableAnnotation(argumentType, out var argumentReferent))
            argumentType = argumentReferent;
        parameter = TypeIdentity.Canonicalize(parameterType);
        argument = TypeIdentity.Canonicalize(argumentType);

        return TypeIdentity.TrySplitGeneric(parameter, out var parameterName, out var parameterArguments)
            && TypeIdentity.TrySplitGeneric(argument, out var argumentName, out var argumentArguments)
            && parameterArguments.Count == 1
            && argumentArguments.Count == 1
            && NullabilityChecker.SameGenericDefinition(parameterName, argumentName)
            && IsSupportedStringContainer(parameterName)
            && ((parameterArguments[0] == "STRING" && argumentArguments[0] == "STRING?")
                || (parameterArguments[0] == "STRING?" && argumentArguments[0] == "STRING"));
    }

    private static bool IsSupportedStringContainer(string name) =>
        name[(name.LastIndexOf('.') + 1)..] is
            "List" or "IList" or "IEnumerable"
            or "IReadOnlyList" or "ICollection" or "IReadOnlyCollection";

    private sealed record ArgumentMapping(
        int[] ParameterMap,
        bool[] ExpandedParams,
        int OmittedOptionalCount,
        bool UsesExpandedParams);

    private static IEnumerable<ArgumentMapping> MapArguments(
        FunctionSymbol function,
        int argumentCount,
        IReadOnlyList<string?>? argumentNames)
    {
        var parameterMap = new int[argumentCount];
        var expandedParams = new bool[argumentCount];
        var assigned = new bool[function.Parameters.Count];
        var paramsCandidates = function.Parameters
            .Select((parameter, index) => (parameter, index))
            .Where(item => item.parameter.Modifier.HasFlag(ParameterModifier.Params))
            .Select(item => item.index)
            .Take(2)
            .ToArray();
        if (paramsCandidates.Length > 1)
            yield break;
        var paramsIndex = paramsCandidates.Length == 0 ? -1 : paramsCandidates[0];
        if (paramsIndex >= 0 && paramsIndex != function.Parameters.Count - 1)
            yield break;

        var nextPositional = 0;
        var positionalParamsArguments = new List<int>();
        var namedParamsAssigned = false;

        for (var argumentIndex = 0; argumentIndex < argumentCount; argumentIndex++)
        {
            var argumentName = argumentNames != null && argumentIndex < argumentNames.Count
                ? argumentNames[argumentIndex]
                : null;

            int parameterIndex;
            if (!string.IsNullOrWhiteSpace(argumentName))
            {
                parameterIndex = function.Parameters
                    .Select((parameter, index) => (parameter, index))
                    .Where(item => string.Equals(item.parameter.Name, argumentName, StringComparison.Ordinal))
                    .Select(item => item.index)
                    .DefaultIfEmpty(-1)
                    .First();

                // v0.17 R4(d) / #1127. A named argument matching NO parameter
                // leaves parameterIndex at -1, and when the candidate has no
                // `params` parameter `paramsIndex` is -1 too — so the equality
                // below holds and `assigned[-1]` throws
                // IndexOutOfRangeException, taking down the binder on input that
                // is merely wrong. The candidate simply does not accept this
                // call: no parameter bears that name.
                if (parameterIndex < 0)
                    yield break;

                if (parameterIndex == paramsIndex)
                {
                    if (assigned[parameterIndex])
                        yield break;
                    assigned[parameterIndex] = true;
                    namedParamsAssigned = true;
                }
            }
            else
            {
                while (nextPositional < assigned.Length
                       && assigned[nextPositional]
                       && nextPositional != paramsIndex)
                {
                    nextPositional++;
                }

                if (nextPositional < assigned.Length && nextPositional != paramsIndex)
                {
                    parameterIndex = nextPositional++;
                    assigned[parameterIndex] = true;
                }
                else if (paramsIndex >= 0)
                {
                    if (assigned[paramsIndex])
                        yield break;
                    parameterIndex = paramsIndex;
                    expandedParams[argumentIndex] = true;
                    positionalParamsArguments.Add(argumentIndex);
                }
                else
                {
                    yield break;
                }
            }

            if (parameterIndex < 0 || parameterIndex >= assigned.Length)
                yield break;
            if (!string.IsNullOrWhiteSpace(argumentName)
                && parameterIndex != paramsIndex
                && assigned[parameterIndex])
            {
                yield break;
            }

            parameterMap[argumentIndex] = parameterIndex;
            if (parameterIndex != paramsIndex)
                assigned[parameterIndex] = true;
        }

        var omittedOptionalCount = 0;
        for (var index = 0; index < function.Parameters.Count; index++)
        {
            if (index == paramsIndex)
                continue;
            if (assigned[index])
                continue;
            if (!function.Parameters[index].IsOptional)
                yield break;
            omittedOptionalCount++;
        }

        if (paramsIndex < 0)
        {
            yield return new ArgumentMapping(
                parameterMap,
                expandedParams,
                omittedOptionalCount,
                UsesExpandedParams: false);
            yield break;
        }

        if (positionalParamsArguments.Count == 1)
        {
            var normalExpanded = (bool[])expandedParams.Clone();
            normalExpanded[positionalParamsArguments[0]] = false;
            yield return new ArgumentMapping(
                (int[])parameterMap.Clone(),
                normalExpanded,
                omittedOptionalCount,
                UsesExpandedParams: false);
        }

        yield return new ArgumentMapping(
            parameterMap,
            expandedParams,
            omittedOptionalCount,
            UsesExpandedParams: !namedParamsAssigned
                && (positionalParamsArguments.Count != 1
                    || expandedParams.Any(value => value)));
    }

    private static string? GetParamsElementType(string typeName)
    {
        var type = typeName.Trim();
        if (AttributeHelper.TryUnwrapNullableAnnotation(type, out var referent))
            type = referent.Trim();
        if (type.StartsWith('[') && type.EndsWith(']') && type.Length > 2)
            return type[1..^1].Trim();
        if (type.EndsWith("[]", StringComparison.Ordinal) && type.Length > 2)
            return type[..^2].Trim();
        return null;
    }

    private static ParameterModifier GetArgumentModifier(
        IReadOnlyList<string?>? argumentModifiers,
        int argumentIndex)
    {
        if (argumentModifiers == null || argumentIndex >= argumentModifiers.Count)
            return ParameterModifier.None;

        return argumentModifiers[argumentIndex]?.ToLowerInvariant() switch
        {
            null or "" => ParameterModifier.None,
            "ref" => ParameterModifier.Ref,
            "out" => ParameterModifier.Out,
            "in" => ParameterModifier.In,
            _ => (ParameterModifier)(-1),
        };
    }

    private static bool ModifiersMatch(ParameterModifier parameterModifier, ParameterModifier argumentModifier)
    {
        var callSiteModifier = parameterModifier
            & (ParameterModifier.Ref | ParameterModifier.Out | ParameterModifier.In);
        return callSiteModifier == argumentModifier;
    }

    /// <summary>
    /// Calculates the Levenshtein distance between two strings.
    /// </summary>
    private static int LevenshteinDistance(string s1, string s2)
    {
        if (string.IsNullOrEmpty(s1))
            return string.IsNullOrEmpty(s2) ? 0 : s2.Length;
        if (string.IsNullOrEmpty(s2))
            return s1.Length;

        var m = s1.Length;
        var n = s2.Length;

        var prev = new int[n + 1];
        var curr = new int[n + 1];

        for (var j = 0; j <= n; j++)
            prev[j] = j;

        for (var i = 1; i <= m; i++)
        {
            curr[0] = i;

            for (var j = 1; j <= n; j++)
            {
                var cost = s1[i - 1] == s2[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[n];
    }
}
