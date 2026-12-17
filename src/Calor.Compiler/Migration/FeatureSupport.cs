using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Calor.Compiler.Migration;

/// <summary>
/// Defines the support level for a C# feature during migration.
/// </summary>
public enum SupportLevel
{
    /// <summary>Feature is fully supported with direct mapping.</summary>
    Full,

    /// <summary>Feature is partially supported, may need manual review.</summary>
    Partial,

    /// <summary>Feature is not supported and will be skipped.</summary>
    NotSupported,

    /// <summary>Feature requires manual intervention.</summary>
    ManualRequired
}

/// <summary>
/// Describes a feature and its support status.
/// </summary>
public sealed class FeatureInfo
{
    public required string Name { get; init; }
    public required SupportLevel Support { get; init; }
    public string? Description { get; init; }
    public string? Workaround { get; init; }
}

/// <summary>
/// Registry of supported C# features for Calor conversion.
/// </summary>
public static class FeatureSupport
{
    internal const string DefaultLambdaParameterDescription =
        "For a C# 12 lambda with a default parameter, the converter preserves the enclosing statement or member " +
        "as raw C# even when every call supplies the argument.";
    internal const string UsingTypeAliasDescription =
        "The migration analyzer flags type aliases, but default conversion round-trips the C# 12 tuple alias " +
        "using Point = (int X, int Y) and its field access without raw C#. Other alias targets are not guaranteed.";

    /// <summary>
    /// All feature support information indexed by feature name.
    /// </summary>
    private static readonly Dictionary<string, FeatureInfo> Features = new(StringComparer.OrdinalIgnoreCase)
    {
        // Fully supported features
        ["class"] = new FeatureInfo
        {
            Name = "class",
            Support = SupportLevel.Full,
            Description = "Instance classes become class definitions; static classes become named modules with static functions and members, preserving their C# type names and lexical namespace scopes"
        },
        ["interface"] = new FeatureInfo
        {
            Name = "interface",
            Support = SupportLevel.Partial,
            Description = "Public abstract signature-only methods, properties, and indexers are native; interfaces with non-representable contract members are preserved whole as counted C# interop",
            Workaround = "Keep default, static abstract/virtual, private, event, and nested-type interface contracts as exact C# interop"
        },
        ["record"] = new FeatureInfo
        {
            Name = "record",
            Support = SupportLevel.Full,
            Description = "Record classes and mutable or readonly record structs, including those nested in classes and structs, preserve positional constructors, property mutability, record identity, copying, equality and member bodies. Partial or unsafe records, records nested in interfaces, records or conditional member branches, explicit new hiding, positional parameter attributes/modifiers, unclassified bases, named or by-reference base arguments, conditional and unrepresented members preserve exact C# with an explicit reason.",
            Workaround = null
        },
        ["struct"] = new FeatureInfo
        {
            Name = "struct",
            Support = SupportLevel.Full,
            Description = "Structs are converted to Calor struct definitions"
        },
        ["enum"] = new FeatureInfo
        {
            Name = "enum",
            Support = SupportLevel.Full,
            Description = "Enums are converted to Calor enum definitions"
        },
        ["method"] = new FeatureInfo
        {
            Name = "method",
            Support = SupportLevel.Full,
            Description = "Methods are converted to Calor function definitions"
        },
        ["property"] = new FeatureInfo
        {
            Name = "property",
            Support = SupportLevel.Full,
            Description = "Properties are converted to Calor property definitions"
        },
        ["indexer"] = new FeatureInfo
        {
            Name = "indexer",
            Support = SupportLevel.Full,
            Description = "Indexers (this[]) are converted to Calor indexer definitions"
        },
        ["field"] = new FeatureInfo
        {
            Name = "field",
            Support = SupportLevel.Full,
            Description = "Fields are converted to Calor field definitions"
        },
        ["constructor"] = new FeatureInfo
        {
            Name = "constructor",
            Support = SupportLevel.Full,
            Description = "Constructors are converted to Calor constructors"
        },
        ["if"] = new FeatureInfo
        {
            Name = "if",
            Support = SupportLevel.Full,
            Description = "If statements are converted to Calor IF blocks"
        },
        ["for"] = new FeatureInfo
        {
            Name = "for",
            Support = SupportLevel.Partial,
            Description = "Proven constant int loops use native ranges. Other loops use scoped native while lowering that reevaluates conditions and preserves continue/finally/disposal order. Order-sensitive header expressions and operations keep the containing member as C# interop; ref locals, pattern/out header variables and tuple headers use explicit loop interop."
        },
        ["foreach"] = new FeatureInfo
        {
            Name = "foreach",
            Support = SupportLevel.Full,
            Description = "Foreach loops are converted to Calor FOREACH blocks"
        },
        ["while"] = new FeatureInfo
        {
            Name = "while",
            Support = SupportLevel.Full,
            Description = "While loops are converted to Calor WHILE blocks"
        },
        ["switch"] = new FeatureInfo
        {
            Name = "switch",
            Support = SupportLevel.Full,
            Description = "Switch statements are converted to Calor MATCH blocks"
        },
        ["try-catch"] = new FeatureInfo
        {
            Name = "try-catch",
            Support = SupportLevel.Full,
            Description = "Try/catch/finally blocks are converted to Calor TRY blocks"
        },
        ["async-await"] = new FeatureInfo
        {
            Name = "async-await",
            Support = SupportLevel.Full,
            Description = "Async/await is converted to Calor async functions"
        },
        ["lambda"] = new FeatureInfo
        {
            Name = "lambda",
            Support = SupportLevel.Full,
            Description = "Lambda expressions are converted to Calor lambda syntax"
        },
        ["generics"] = new FeatureInfo
        {
            Name = "generics",
            Support = SupportLevel.Full,
            Description = "Generic types and methods are supported"
        },
        ["pattern-matching-basic"] = new FeatureInfo
        {
            Name = "pattern-matching-basic",
            Support = SupportLevel.Full,
            Description = "Basic pattern matching (type, constant, var) is supported"
        },
        // 0.25 F2 (#906): the umbrella claim is Partial. Interpolated strings whose C# target
        // receives the formatted string, and FormattableString/IFormattable targets, convert
        // natively; custom interpolated-string handlers do not.
        ["string-interpolation"] = new FeatureInfo
        {
            Name = "string-interpolation",
            Support = SupportLevel.Partial,
            Description = "Interpolated strings assigned, returned or passed as string or object convert natively, keeping format specifiers, alignment, culture and hole order. FormattableString and IFormattable targets with at least one hole convert natively with an explicit cast that keeps the selected overload. [InterpolatedStringHandler] targets (custom and .NET handler overloads such as StringBuilder.Append) and hole-free FormattableString targets keep their statement as C# interop; holes outside the native subset keep their C# text",
            Workaround = "Keep handler-based calls (logging, assertion and builder APIs) as C# interop, or pass a formatted string to a string overload"
        },
        ["string-interpolation-to-string"] = new FeatureInfo
        {
            Name = "string-interpolation-to-string",
            Support = SupportLevel.Full,
            Description = "An interpolated string whose target receives the formatted string (string, object) converts to a native Calor string with ${...} holes"
        },
        ["string-interpolation-formattable"] = new FeatureInfo
        {
            Name = "string-interpolation-formattable",
            Support = SupportLevel.Partial,
            Description = "An interpolated string with at least one hole targeting FormattableString or IFormattable converts natively with an explicit cast to that type, so the same overload is selected. Hole-free targets are preserved (string-interpolation-formattable-constant), and holes outside the native subset keep their C# text (string-interpolation-hole)",
            Workaround = "Review preserved hole-free FormattableString calls; they stay C# interop"
        },
        ["string-interpolation-handler"] = new FeatureInfo
        {
            Name = "string-interpolation-handler",
            Support = SupportLevel.NotSupported,
            Description = "An interpolated string (or a + chain of them) passed to an [InterpolatedStringHandler] parameter cannot be represented in Calor; the enclosing statement or member is preserved as C# interop, or the conversion fails when preservation is off",
            Workaround = "Keep the call as C# interop, or call a string overload with an already formatted string"
        },
        ["string-interpolation-formattable-constant"] = new FeatureInfo
        {
            Name = "string-interpolation-formattable-constant",
            Support = SupportLevel.NotSupported,
            Description = "An interpolated string with no holes targeting FormattableString or IFormattable (for example FormattableString.Invariant($\"text\")) has no Calor form; the enclosing statement or member is preserved as C# interop",
            Workaround = "Keep the call as C# interop, or pass a plain string"
        },
        ["string-interpolation-hole"] = new FeatureInfo
        {
            Name = "string-interpolation-hole",
            Support = SupportLevel.Partial,
            Description = "Holes made of names, string/char/bool/int literals, doubles with a fractional part, dotted member access, operators, nameof, typeof, and calls with a dotted target and positional arguments convert natively. Other holes (object creation, indexing, ?., ?:, lambdas, named or ref arguments, generic calls) have no native form since 0.30 retired inline raw C# holes; the containing member is preserved as C# interop",
            Workaround = "Move the expression into a local before the interpolated string to convert it natively"
        },
        ["null-coalescing"] = new FeatureInfo
        {
            Name = "null-coalescing",
            Support = SupportLevel.Full,
            Description = "Null coalescing operators are converted"
        },
        ["null-conditional"] = new FeatureInfo
        {
            Name = "null-conditional",
            Support = SupportLevel.Full,
            Description = "Null conditional operators are converted"
        },

        // Partially supported features
        ["conditional-access-shape"] = new FeatureInfo
        {
            Name = "conditional-access-shape",
            Support = SupportLevel.Partial,
            Description = "Conditional member and positional invocation chains convert natively. Conditional indexing, named/ref arguments, generic conditional calls and unsupported grouping preserve the original expression as counted C# interop",
            Workaround = "Keep the counted interop, or express the null check and dependent operations as explicit statements"
        },
        ["conditional-expression-hoisting"] = new FeatureInfo
        {
            Name = "conditional-expression-hoisting",
            Support = SupportLevel.Partial,
            Description = "Conditional calls and throw expressions remain in their native evaluation region. Update/assignment operands and conversions requiring unsafe eager preludes preserve the original expression as counted C# interop; updates use assignment nodes when lowered to statements",
            Workaround = "Keep the counted interop, or express conditional side effects as explicit statements before converting"
        },
        ["array-element-block"] = new FeatureInfo
        {
            Name = "array-element-block",
            Support = SupportLevel.NotSupported,
            Description = "Statement-only array elements require counted C# preservation when inline emission or safe typed hoisting is unavailable. Anonymous objects and ordinary collection initializers use inline native syntax",
            Workaround = "Bind the element to a local first, then use the local in the array"
        },
        ["linq-method"] = new FeatureInfo
        {
            Name = "linq-method",
            Support = SupportLevel.Full,
            Description = "LINQ method syntax is fully supported with chained call decomposition"
        },
        ["linq-query"] = new FeatureInfo
        {
            Name = "linq-query",
            Support = SupportLevel.Partial,
            Description = "Single-from enumerable queries and simple terminal join-select queries use method chains; group retains both key and element selectors. Query providers/unresolved invocation sources, typed ranges, nonidentity continuations and transparent-identifier scopes (let, complex joins and additional from) are explicitly preserved as C# interop. A complex or unresolved selector keeps the containing member as C# interop so it stays deferred."
        },
        ["array-initializer"] = new FeatureInfo
        {
            Name = "array-initializer",
            Support = SupportLevel.Full,
            Description = "Bare array initializers are converted to Calor array nodes"
        },
        ["object-initializer"] = new FeatureInfo
        {
            Name = "object-initializer",
            Support = SupportLevel.Full,
            Description = "Object initializers of plain Name = value assignments are represented by object-creation nodes with property assignments; other shapes are preserved (initializer-interop)"
        },
        ["initializer-interop"] = new FeatureInfo
        {
            Name = "initializer-interop",
            Support = SupportLevel.Partial,
            Description = "Object and collection initializers with no faithful native form are preserved verbatim as inline C# interop and reported as a loss: nested member initializers (P = { ... }), indexer and multi-value element initializers, Add-collections other than List<T>/HashSet<T>, values or constructor arguments the emitter could hoist ahead of the constructor, and initializers outside a local, field or property initializer, return, expression or lambda body, foreach source, switch arm or plain assignment statement (a tuple, anonymous object or collection expression holding one is preserved whole). Event field initializers keep their member as C#."
        },
        ["dictionary-initializer"] = new FeatureInfo
        {
            Name = "dictionary-initializer",
            Support = SupportLevel.Partial,
            Description = "Literal Add-style Dictionary initializers in direct local bindings and returns use dictionary-literal nodes. Other contexts, index setters, constructor/comparer arguments, nonliteral entries, target-typed initializers and other concrete dictionary types are explicitly preserved as converter-owned inline C# interop to retain their operations, type initialization order and evaluation timing."
        },
        ["list-initializer"] = new FeatureInfo
        {
            Name = "list-initializer",
            Support = SupportLevel.Full,
            Description = "List initializers are represented by list-literal nodes"
        },
        ["hashset-initializer"] = new FeatureInfo
        {
            Name = "hashset-initializer",
            Support = SupportLevel.Full,
            Description = "HashSet initializers are represented by set-literal nodes"
        },
        ["anonymous-type"] = new FeatureInfo
        {
            Name = "anonymous-type",
            Support = SupportLevel.Full,
            Description = "Anonymous objects use native new { Name = expression } syntax and anonymous-object nodes, retaining initializer order and allocation effects"
        },
        ["foreach-index"] = new FeatureInfo
        {
            Name = "foreach-index",
            Support = SupportLevel.Full,
            Description = "Foreach nodes can carry an optional index variable"
        },
        ["ref-parameter"] = new FeatureInfo
        {
            Name = "ref-parameter",
            Support = SupportLevel.Partial,
            // #943 (D1 RO-REP-1, RO-UNS-1): native ref parameters and §A{ref} arguments; no tuple form.
            Description = "ref parameters and ref arguments convert natively and pass the caller's storage, never a copy. " +
                "Ref locals and returns, conditional refs, scoped and ref readonly parameters, this-ref extensions, " +
                "by-reference delegates, constructor and indexer arguments, and method-generic out/in or nullable-type-parameter ref declarations are preserved as C#. " +
                "Plain ref T method parameters use the same native storage-preserving form",
            Workaround = "Keep the preserved member as C# interop; no tuple or wrapper form is equivalent"
        },
        ["out-parameter"] = new FeatureInfo
        {
            Name = "out-parameter",
            Support = SupportLevel.Partial,
            // #943 (D1 RO-REP-1, RO-NULL-3/4): native out parameters and §A{out} arguments.
            Description = "out parameters and out arguments convert natively, including out _ discards. Flow attributes such as " +
                "[NotNullWhen] are copied but inert. Method-generic out parameters are preserved as C#",
            Workaround = "Keep the preserved member as C# interop; no return-value-only form is equivalent"
        },
        ["pattern-matching-advanced"] = new FeatureInfo
        {
            Name = "pattern-matching-advanced",
            Support = SupportLevel.Partial,
            Description = "Advanced patterns (list, property, relational) may be simplified",
            Workaround = "Review converted patterns for semantic correctness"
        },
        ["attributes"] = new FeatureInfo
        {
            Name = "attributes",
            Support = SupportLevel.Full,
            Description = "Attributes are preserved via [@Name] syntax with proper AST"
        },
        ["dynamic"] = new FeatureInfo
        {
            Name = "dynamic",
            Support = SupportLevel.Partial,
            Description = "Dynamic type is converted to 'any' with warning",
            Workaround = "Consider using generics or interfaces"
        },

        // Not supported features
        ["relational-pattern"] = new FeatureInfo
        {
            Name = "relational-pattern",
            Support = SupportLevel.Full,
            Description = "Relational patterns (is > x, is < x) are converted to comparison expressions"
        },
        ["compound-pattern"] = new FeatureInfo
        {
            Name = "compound-pattern",
            Support = SupportLevel.Full,
            Description = "Compound patterns (and/or) are converted to boolean expressions"
        },
        ["generic-type-constraint"] = new FeatureInfo
        {
            Name = "generic-type-constraint",
            Support = SupportLevel.Full,
            Description = "Generic type constraints are represented by constraint clauses"
        },
        ["goto"] = new FeatureInfo
        {
            Name = "goto",
            Support = SupportLevel.Full,
            Description = "Goto statements are represented by goto nodes"
        },
        ["labeled-statement"] = new FeatureInfo
        {
            Name = "labeled-statement",
            Support = SupportLevel.Full,
            Description = "Labeled statements are represented by label nodes"
        },
        ["unsafe"] = new FeatureInfo
        {
            Name = "unsafe",
            Support = SupportLevel.Full,
            Description = "Unsafe code blocks are represented by unsafe block nodes"
        },
        ["pointer"] = new FeatureInfo
        {
            Name = "pointer",
            Support = SupportLevel.NotSupported,
            Description = "Address-of (&x) and pointer dereference (*p) have no native Calor form yet; the containing member is preserved as C# interop",
            Workaround = "Keep pointer code in a C# member, or use Span<T> and indexing"
        },
        ["stackalloc"] = new FeatureInfo
        {
            Name = "stackalloc",
            Support = SupportLevel.NotSupported,
            Description = "stackalloc has no native Calor form yet; the containing member is preserved as C# interop",
            Workaround = "Keep the stackalloc in a C# member, or allocate an array"
        },
        ["event-subscription"] = new FeatureInfo
        {
            Name = "event-subscription",
            Support = SupportLevel.Partial,
            Description = "Resolved event statements use add and remove without reading the event. Unresolved targets, ambiguous parenthesized operands and handlers requiring statement hoists are preserved as C# interop.",
            Workaround = "Supply the event declaration when converting and keep handler evaluation inline."
        },
        ["fixed"] = new FeatureInfo
        {
            Name = "fixed",
            Support = SupportLevel.Full,
            Description = "Fixed statements are represented by fixed statement nodes"
        },
        ["volatile"] = new FeatureInfo
        {
            Name = "volatile",
            Support = SupportLevel.Full,
            Description = "Volatile modifier is passed through to generated C# fields"
        },

        // Manual required
        ["extension-method"] = new FeatureInfo
        {
            Name = "extension-method",
            Support = SupportLevel.Full,
            Description = "Extension methods are converted with 'this' parameter modifier preserved"
        },
        ["operator-overload"] = new FeatureInfo
        {
            Name = "operator-overload",
            Support = SupportLevel.Full,
            Description = "Operator overload declarations generate op_ CIL-convention methods. The converter writes each operator's required explicit effect row, synthesized from the emitted native body"
        },
        ["implicit-conversion"] = new FeatureInfo
        {
            Name = "implicit-conversion",
            Support = SupportLevel.Full,
            Description = "Implicit conversion declarations generate op_Implicit methods"
        },
        ["explicit-conversion"] = new FeatureInfo
        {
            Name = "explicit-conversion",
            Support = SupportLevel.Full,
            Description = "Explicit conversion declarations generate op_Explicit methods"
        },

        // Additional features based on agent feedback
        ["yield-return"] = new FeatureInfo
        {
            Name = "yield-return",
            Support = SupportLevel.Full,
            Description = "Yield return/break statements are converted to Calor yield syntax"
        },
        ["is-type-pattern"] = new FeatureInfo
        {
            Name = "is-type-pattern",
            Support = SupportLevel.Full,
            Description = "Type test patterns (is Type) are fully supported via TypeOperationNode"
        },
        ["generic-method-expression"] = new FeatureInfo
        {
            Name = "generic-method-expression",
            Support = SupportLevel.Partial,
            Description = "Generic method calls like Factory<T>.Create() in expressions may have issues",
            Workaround = "Assign generic method results to intermediate variables before use"
        },
        ["equals-operator"] = new FeatureInfo
        {
            Name = "equals-operator",
            Support = SupportLevel.Full,
            Description = "Custom == and != operator declarations generate op_Equality/op_Inequality methods"
        },
        ["primary-constructor"] = new FeatureInfo
        {
            Name = "primary-constructor",
            Support = SupportLevel.Full,
            Description = "Primary constructors (class Foo(int x)) are converted to readonly fields",
            Workaround = null
        },
        ["range-expression"] = new FeatureInfo
        {
            Name = "range-expression",
            Support = SupportLevel.Full,
            Description = "Range expressions (0..5, ..5, 5..) are represented by range-expression nodes"
        },
        ["index-from-end"] = new FeatureInfo
        {
            Name = "index-from-end",
            Support = SupportLevel.Full,
            Description = "Index from end expressions (^1) are represented by index-from-end nodes"
        },
        ["target-typed-new"] = new FeatureInfo
        {
            Name = "target-typed-new",
            Support = SupportLevel.Partial,
            Description = "Target-typed new with arguments is converted using 'object' placeholder type",
            Workaround = "Review and replace 'object' with the correct type name"
        },
        ["null-conditional-method"] = new FeatureInfo
        {
            Name = "null-conditional-method",
            Support = SupportLevel.Partial,
            Description = "Null-conditional method calls (obj?.Method()) are converted with AST-based args",
            Workaround = "Review converted null-conditional method calls for correctness"
        },
        ["named-argument"] = new FeatureInfo
        {
            Name = "named-argument",
            Support = SupportLevel.Full,
            Description = "Named arguments (param: value) are supported on method and constructor calls, including target-typed new"
        },
        ["declaration-pattern"] = new FeatureInfo
        {
            Name = "declaration-pattern",
            Support = SupportLevel.Full,
            Description = "Declaration patterns (is Type name) are fully supported via TypeOperationNode with variable binding"
        },
        ["throw-expression"] = new FeatureInfo
        {
            Name = "throw-expression",
            Support = SupportLevel.Full,
            Description = "Throw expressions retain their expression evaluation region"
        },
        ["nameof"] = new FeatureInfo
        {
            Name = "nameof",
            Support = SupportLevel.Full,
            Description = "nameof() expressions are preserved as (nameof x) in Calor and emit nameof(x) in C#"
        },
        ["nested-generic-type"] = new FeatureInfo
        {
            Name = "nested-generic-type",
            Support = SupportLevel.Full,
            Description = "Nested generic types like Dictionary<string, List<int>> are fully supported with inline angle bracket syntax"
        },
        ["nested-type"] = new FeatureInfo
        {
            Name = "nested-type",
            Support = SupportLevel.Full,
            Description = "Nested type declarations (classes, structs, interfaces, enums inside other types) are supported"
        },
        ["out-var"] = new FeatureInfo
        {
            Name = "out-var",
            Support = SupportLevel.Partial,
            // #943 (D1 RO-DECL-1): the bounded lowering.
            Description = "out var x / out T x in an expression statement, local declaration, return or if condition directly " +
                "in a block lowers to a mutable binding before the statement when the type is expressible and the name collides " +
                "with nothing in scope (it starts at default). Chained assignments, a visible symbol named default, loop, using and lock headers, lambdas, queries, interpolation holes, filters, " +
                "initializers and expression-bodied members are preserved as C#",
            Workaround = "Declare the variable before the statement and pass it with out"
        },

        // Phase 2 features
        ["in-parameter"] = new FeatureInfo
        {
            Name = "in-parameter",
            Support = SupportLevel.Full,
            // #943 (D1 RO-LV-3, RO-CALL-3): the parameter form is native; some call sites are preserved.
            Description = "in parameters and in arguments convert natively (a C# ref argument to an in parameter becomes an in argument). " +
                "A call statement that omits in, or whose by-reference operand contains a call, creation, assignment or ++/-- or " +
                "indexes a non-array, stays converter-owned C# interop; in indexer parameters preserve the member"
        },
        ["checked-block"] = new FeatureInfo
        {
            Name = "checked-block",
            Support = SupportLevel.Partial,
            Description = "A single in-place value return becomes return checked(expr) or return unchecked(expr). Other blocks, including declarations, nested functions and directives, stay raw C# by default."
        },
        ["checked-expression"] = new FeatureInfo
        {
            Name = "checked-expression",
            Support = SupportLevel.Full,
            Description = "checked expressions retain their lexical overflow scope, including nested overrides and casts"
        },
        ["unchecked-expression"] = new FeatureInfo
        {
            Name = "unchecked-expression",
            Support = SupportLevel.Full,
            Description = "unchecked expressions retain their lexical overflow scope, including nested overrides and casts"
        },
        ["with-expression"] = new FeatureInfo
        {
            Name = "with-expression",
            Support = SupportLevel.Full,
            Description = "with expressions (record copying) are represented by record-copy nodes"
        },
        ["init-accessor"] = new FeatureInfo
        {
            Name = "init-accessor",
            Support = SupportLevel.Full,
            Description = "init keyword is handled in property accessors"
        },
        ["required-member"] = new FeatureInfo
        {
            Name = "required-member",
            Support = SupportLevel.Full,
            Description = "required modifier on properties and fields is detected and emitted"
        },
        ["list-pattern"] = new FeatureInfo
        {
            Name = "list-pattern",
            Support = SupportLevel.Full,
            Description = "list/slice patterns ([a, b, ..rest])"
        },
        ["static-abstract-member"] = new FeatureInfo
        {
            Name = "static-abstract-member",
            Support = SupportLevel.NotSupported,
            Description = "static abstract/virtual interface members are not supported",
            Workaround = "Use instance methods or regular static methods"
        },
        ["ref-struct"] = new FeatureInfo
        {
            Name = "ref-struct",
            Support = SupportLevel.NotSupported,
            Description = "ref struct types are preserved whole as counted C# interop so stack-only semantics remain exact",
            Workaround = "Keep the type as exact C# interop or use a regular struct only when stack-only behavior is unnecessary"
        },

        // Phase 3 features
        ["lock-statement"] = new FeatureInfo
        {
            Name = "lock-statement",
            Support = SupportLevel.Full,
            Description = "Lock statements are represented by lock nodes with full semantics"
        },
        ["await-foreach"] = new FeatureInfo
        {
            Name = "await-foreach",
            Support = SupportLevel.NotSupported,
            Description = "Members containing await foreach are preserved whole as counted C# interop so async enumeration and disposal semantics remain exact",
            Workaround = "Keep the containing member as exact C# interop"
        },
        ["await-using"] = new FeatureInfo
        {
            Name = "await-using",
            Support = SupportLevel.NotSupported,
            Description = "Members containing await using statements or declarations are preserved whole as counted C# interop so asynchronous disposal remains exact",
            Workaround = "Keep the containing member as exact C# interop"
        },
        ["scoped-parameter"] = new FeatureInfo
        {
            Name = "scoped-parameter",
            Support = SupportLevel.NotSupported,
            Description = "Members with scoped parameters are preserved whole as counted C# interop so ref-safety semantics are not stripped",
            Workaround = "Keep the containing member as exact C# interop until scoped ref-safety is modeled"
        },
        ["using-declaration"] = new FeatureInfo
        {
            Name = "using-declaration",
            Support = SupportLevel.Partial,
            Description = "Synchronous using declarations become nested using blocks around the rest of the scope. Blocks with directives or later local functions may stay in C#.",
            Workaround = "Write explicit using blocks with the same lifetime"
        },
        ["standalone-block"] = new FeatureInfo
        {
            Name = "standalone-block",
            Support = SupportLevel.NotSupported,
            Description = "Members containing bare statement blocks are preserved whole as counted C# interop so lexical scope and every child statement remain exact",
            Workaround = "Keep the containing member as exact C# interop until standalone lexical scopes have a native Calor node"
        },
        ["collection-expression"] = new FeatureInfo
        {
            Name = "collection-expression",
            Support = SupportLevel.Partial,
            Description = "Array-targeted collection expressions convert natively; other targets preserve C# to retain their runtime collection type"
        },
        ["readonly-struct"] = new FeatureInfo
        {
            Name = "readonly-struct",
            Support = SupportLevel.Full,
            Description = "Readonly structs are converted with struct and readonly modifiers"
        },
        // #772: preservation is the production default. The aggregate remains
        // Partial because interface/enum-member directive placement still falls
        // back to verbatim interop rather than native member nodes.
        ["preprocessor-directive"] = new FeatureInfo
        {
            Name = "preprocessor-directive",
            Support = SupportLevel.Partial,
            Description = "Default conversion preserves all #if/#elif/#else branches as explicit conditional-compilation AST across module declarations/usings, class and struct members, statements, nesting, and partial declarations",
            Workaround = "Interface and enum member-level directives may use verbatim interop; review those counted preservation boundaries"
        },
        ["conditional-declaration"] = new FeatureInfo
        {
            Name = "conditional-declaration",
            Support = SupportLevel.Partial,
            Description = "Conditional declarations preserve every branch in source order, using explicit interop whenever a declaration is not natively representable",
            Workaround = "Review InteropPreserved losses; preservation is lossless but not fully native"
        },
        ["conditional-member"] = new FeatureInfo
        {
            Name = "conditional-member",
            Support = SupportLevel.NotSupported,
            Description = "Class and struct member branches use conditional-compilation AST; interface and enum member branches may require verbatim interop",
            Workaround = "Review interface and enum member-level conditional blocks"
        },
        ["conditional-statement"] = new FeatureInfo
        {
            Name = "conditional-statement",
            Support = SupportLevel.NotSupported,
            Description = "Method block statement branches preserve #if/#elif/#else nesting as conditional-compilation AST; unsupported statement shapes remain explicit interop",
            Workaround = "Review counted interop inside complex switch/accessor/lambda directive placements"
        },
        ["conditional-unmodeled-placement"] = new FeatureInfo
        {
            Name = "conditional-unmodeled-placement",
            Support = SupportLevel.Partial,
            Description = "An optional parameterless receiver call inside a returned expression lambda can lift to two pp return branches. Other expression fragments, parameter lists, accessors, switch sections and local functions retain their enclosing C# boundary.",
            Workaround = "Review preserved C# for placements that cannot lift to complete statements"
        },
        ["conditional-top-level-statement"] = new FeatureInfo
        {
            Name = "conditional-top-level-statement",
            Support = SupportLevel.NotSupported,
            Description = "A compilation unit containing conditional top-level statements is preserved verbatim as global C# interop",
            Workaround = "Keep the compilation unit as C# interop until top-level conditional statements are modeled natively"
        },
        ["top-level-directive-ordering"] = new FeatureInfo
        {
            Name = "top-level-directive-ordering",
            Support = SupportLevel.NotSupported,
            Description = "Compiler directives interleaved with top-level statements preserve the complete compilation unit verbatim",
            Workaround = "Keep the compilation unit as C# interop until directives can be represented inside synthetic Main without changing scope"
        },
        ["compilation-unit-using-ordering"] = new FeatureInfo
        {
            Name = "compilation-unit-using-ordering",
            Support = SupportLevel.NotSupported,
            Description = "A using directive after a declaration or completed conditional region preserves the complete compilation unit verbatim",
            Workaround = "Keep the source as C# interop so configuration-specific using legality and diagnostics remain unchanged"
        },
        ["conditional-namespace"] = new FeatureInfo
        {
            Name = "conditional-namespace",
            Support = SupportLevel.NotSupported,
            Description = "Conditional namespace wrappers and their branch contents are preserved verbatim at compilation-unit scope",
            Workaround = "Preserve namespace-wrapped branches as compilation-unit C# interop"
        },
        ["interface-method-semantics"] = new FeatureInfo
        {
            Name = "interface-method-semantics",
            Support = SupportLevel.NotSupported,
            Description = "Abstract signature-only interface methods are native; default/private/static/body-bearing methods preserve the declaration as interop",
            Workaround = "Keep non-signature interface methods as exact C# interop declarations"
        },
        ["interface-semantics"] = new FeatureInfo
        {
            Name = "interface-semantics",
            Support = SupportLevel.NotSupported,
            Description = "Accessibility modifiers are native; partial and other non-accessibility modifiers preserve the complete interface as exact C# interop",
            Workaround = "Keep the interface as C# interop until declaration modifiers are represented natively"
        },
        ["interface-property-semantics"] = new FeatureInfo
        {
            Name = "interface-property-semantics",
            Support = SupportLevel.NotSupported,
            Description = "Body-bearing, private, static, virtual, or otherwise non-representable interface properties preserve the containing interface as exact C# interop",
            Workaround = "Keep the containing interface as exact C# interop"
        },
        ["interface-indexer-semantics"] = new FeatureInfo
        {
            Name = "interface-indexer-semantics",
            Support = SupportLevel.NotSupported,
            Description = "Body-bearing, private, static, virtual, or otherwise non-representable interface indexers preserve the containing interface as exact C# interop",
            Workaround = "Keep the containing interface as exact C# interop"
        },
        ["interface-member"] = new FeatureInfo
        {
            Name = "interface-member",
            Support = SupportLevel.NotSupported,
            Description = "Events, nested types, and other non-representable interface members preserve the containing interface as exact C# interop",
            Workaround = "Keep the containing interface as exact C# interop"
        },
        ["delegate-semantics"] = new FeatureInfo
        {
            Name = "delegate-semantics",
            Support = SupportLevel.NotSupported,
            Description = "Public non-generic delegates without attributes or extra modifiers are native; all other delegate declarations preserve exact C# interop",
            Workaround = "Keep attributed, generic, non-public, or modified delegates as exact C# interop"
        },
        ["csharp-script"] = new FeatureInfo
        {
            Name = "csharp-script",
            Support = SupportLevel.NotSupported,
            Description = "Script compilation units, including #r and #load, are preserved by exact whole-unit passthrough",
            Workaround = "Use whole-unit C# script passthrough until native script lowering exists"
        },
        ["compilation-unit-attribute"] = new FeatureInfo
        {
            Name = "compilation-unit-attribute",
            Support = SupportLevel.Partial,
            Description = "Assembly and module attributes support ordinary dotted names, bool, int, string and simple or open-generic typeof arguments, including named assignments. Directives, constructor labels, complex names and other values preserve the whole unit.",
            Workaround = "Keep unsupported metadata in the original compilation unit"
        },
        ["extern-alias"] = new FeatureInfo
        {
            Name = "extern-alias",
            Support = SupportLevel.NotSupported,
            Description = "Compilation units with extern aliases preserve the complete source verbatim",
            Workaround = "Preserve the compilation unit and aliased references as C# interop"
        },
        ["alias-qualified-value"] = new FeatureInfo
        {
            Name = "alias-qualified-value",
            Support = SupportLevel.NotSupported,
            Description = "Value references with global:: or a namespace alias qualifier preserve their containing C# member and qualifier. Qualified types, imports, constraints and nameof keep their existing conversion paths.",
            Workaround = "Keep the original C# member as counted interop; native value expressions do not admit :: qualifiers"
        },

        ["namespace"] = new FeatureInfo
        {
            Name = "namespace",
            Support = SupportLevel.Partial,
            Description = "One namespace scope with no using directives of its own converts natively. Other namespace layouts are recorded as namespace-topology and are usually preserved as whole-file C# interop",
            Workaround = "No action needed: calor convert and calor migrate still write the file, with the original C# preserved exactly inside the .calr output"
        },

        ["namespace-single-scope"] = new FeatureInfo
        {
            Name = "namespace-single-scope",
            Support = SupportLevel.Full,
            Description = "One block-scoped or file-scoped namespace with no using directives of its own converts natively with qualified identities. A namespace with its own using directives is recorded as namespace-topology"
        },

        ["namespace-topology"] = new FeatureInfo
        {
            Name = "namespace-topology",
            Support = SupportLevel.Partial,
            Description = "Several or nested namespaces, types both inside and outside a namespace, or a namespace with its own using directives. For one namespace with its own using directives the converter tries a native projection of those imports and keeps it only when the generated C# compiles and declares the same types; otherwise, and for every other layout, the whole file is preserved as C# (whole-file interop). For separate native files per split-safe top-level namespace, use ConvertProject or calor migrate --split-namespaces",
            Workaround = "No action needed: the file is still written, and the recorded namespace-topology loss shows which files kept their original C#"
        },

        // #777 (WS-W4 D4): local functions are never hoisted to module level — the
        // call site build-breaks or silently rebinds to a same-named member.
        // #1600: only faithful same-point lambda bindings are native.
        ["local-function"] = new FeatureInfo
        {
            Name = "local-function",
            Support = SupportLevel.Partial,
            Description = "A non-capturing, non-generic local function with direct calls after its declaration converts at the same point to a typed lambda binding. Direct self-recursion additionally requires a pure body proved over resolved built-in scalar operations; its lambda captures only an initialized internal self binding. Forward/mutual calls, method-group uses, captures, explicit checked/unchecked regions in recursive bodies, named local-call arguments, unused locals, attributes, async/unsafe/extern, yield, nested locals, ref-like signatures and ref/out/in/params/default parameters preserve the containing member as converter-owned C# interop",
            Workaround = "Use an existing lambda binding with calls after its declaration, or let the converter preserve the original C# member"
        },

        // #1139: a property or indexer accessor that yields is a C# iterator.
        // Calor rejects §YIELD in accessors (Calor0209), so the whole member is
        // preserved verbatim; C# keeps its laziness, finally and exception timing.
        ["iterator-accessor"] = new FeatureInfo
        {
            Name = "iterator-accessor",
            Support = SupportLevel.NotSupported,
            Description = "A property or indexer whose accessor uses yield return/yield break is preserved verbatim as converter-owned C# interop; Calor has no iterator accessors (Calor0209)",
            Workaround = "Move the iterator body into a method and have the accessor return its result, or let the converter preserve the original C# member"
        },

        // #1139: Calor has no partial property or indexer. A native defining
        // declaration would become a second, auto-implemented member (CS0102).
        ["partial-property"] = new FeatureInfo
        {
            Name = "partial-property",
            Support = SupportLevel.NotSupported,
            Description = "Each declaration of a partial property or indexer (C# 13) is preserved verbatim as converter-owned C# interop; Calor has no partial members",
            Workaround = "Merge the defining and implementing declarations into one ordinary property before migration, or let the converter preserve both original C# declarations"
        },

        // Phase 4 features (C# 11-13)
        ["untyped-block-lambda"] = new FeatureInfo
        {
            Name = "untyped-block-lambda",
            Support = SupportLevel.NotSupported,
            Description = "A block-bodied lambda passed as an argument is bound to a temp before the call; when a parameter type cannot be inferred the temp has no C# delegate type, so the containing member is preserved as C# interop",
            Workaround = "Declare the lambda parameter types, or keep the counted interop"
        },

        ["default-lambda-parameter"] = new FeatureInfo
        {
            Name = "default-lambda-parameter",
            Support = SupportLevel.NotSupported,
            Description = DefaultLambdaParameterDescription,
            Workaround = "Pass the default value explicitly at each call that omits the argument before removing the default"
        },
        ["file-scoped-type"] = new FeatureInfo
        {
            Name = "file-scoped-type",
            Support = SupportLevel.NotSupported,
            Description = "File-local classes, structs, interfaces, enums, and delegates are preserved whole as counted C# interop so file-only accessibility remains exact",
            Workaround = "Keep the declaration as exact C# interop"
        },
        ["union"] = new FeatureInfo
        {
            Name = "union",
            Support = SupportLevel.NotSupported,
            Description = "C# 15 union declarations are preserved as C#, not converted to Calor types",
            Workaround = "Keep the union declaration as C# interop"
        },
        ["closed-hierarchy"] = new FeatureInfo
        {
            Name = "closed-hierarchy",
            Support = SupportLevel.NotSupported,
            Description = "C# 15 closed classes and records retain their derivation restrictions in preserved C#",
            Workaround = "Keep the closed declaration as C# interop"
        },
        ["collection-expression-arguments"] = new FeatureInfo
        {
            Name = "collection-expression-arguments",
            Support = SupportLevel.NotSupported,
            Description = "C# 15 collection expressions with constructor arguments retain the with element in preserved C#",
            Workaround = "Keep the enclosing member or statement as C# interop"
        },
        ["extension-indexer"] = new FeatureInfo
        {
            Name = "extension-indexer",
            Support = SupportLevel.NotSupported,
            Description = "C# 15 extension indexers are preserved with their extension receiver",
            Workaround = "Keep the extension block as C# interop"
        },
        ["labeled-loop-jump"] = new FeatureInfo
        {
            Name = "labeled-loop-jump",
            Support = SupportLevel.NotSupported,
            Description = "C# 15 labeled break and continue retain their target in preserved C#",
            Workaround = "Keep the enclosing member or top-level statement as C# interop"
        },
        ["updated-memory-safety"] = new FeatureInfo
        {
            Name = "updated-memory-safety",
            Support = SupportLevel.NotSupported,
            Description = "Preview safe modifiers and unsafe expressions retain their lexical safety context in preserved C#",
            Workaround = "Keep the source as C# interop and enable updated-memory-safety-rules in the consuming compiler"
        },
        ["utf8-string-literal"] = new FeatureInfo
        {
            Name = "utf8-string-literal",
            Support = SupportLevel.Full,
            Description = "UTF-8 string literals (C# 11) are fully supported — u8 suffix is preserved through round-trip",
            Workaround = null
        },
        ["generic-attribute"] = new FeatureInfo
        {
            Name = "generic-attribute",
            Support = SupportLevel.NotSupported,
            Description = "generic attributes (C# 11) are not supported",
            Workaround = "Use typeof() parameter in non-generic attribute"
        },
        ["using-type-alias"] = new FeatureInfo
        {
            Name = "using-type-alias",
            Support = SupportLevel.NotSupported,
            Description = UsingTypeAliasDescription,
            Workaround = "Define explicit record or class types"
        },

        // W1 Slice 3 (#774): char literals are natively represented
        ["char-literal"] = new FeatureInfo
        {
            Name = "char-literal",
            Support = SupportLevel.Full,
            Description = "Char literals use native single-quoted Calor syntax and emit compile-time-constant C# char literals"
        },

        // W1 Slice 3 (#774): escalation feature names — unsupported operator /
        // assignment / label / pattern shapes escalate the containing member to
        // §CSHARP interop instead of silently substituting semantics.
        ["unsupported-binary-operator"] = new FeatureInfo
        {
            Name = "unsupported-binary-operator",
            Support = SupportLevel.NotSupported,
            Description = "Binary operator has no Calor mapping; the containing member is preserved as converter-owned C# interop (never substituted with +)",
            Workaround = "Rewrite using a supported operator or let the converter preserve the original C# member"
        },
        ["unsupported-compound-assignment"] = new FeatureInfo
        {
            Name = "unsupported-compound-assignment",
            Support = SupportLevel.NotSupported,
            Description = "Compound assignment operator (e.g. >>>=) has no Calor mapping; the containing member is preserved as converter-owned C# interop (never emitted as a plain assignment)",
            Workaround = "Rewrite as x = x OP y with a supported operator, or let the converter preserve the original C# member"
        },
        // #1574: an assignment used as a value is hoisted before its statement only where the
        // hoist runs it once and in C#'s order; every other position keeps the statement as C#.
        ["embedded-assignment"] = new FeatureInfo
        {
            Name = "embedded-assignment",
            Support = SupportLevel.NotSupported,
            Description = "An assignment used as a value (a = b = G(), int z = y = G(), return x = G()) converts natively when it is the whole statement, " +
                "a single local initializer or a returned value, that statement sits directly in a block, and every target is a variable, field or property of this or a type: " +
                "the right-hand side runs once into a typed temp. Other positions (conditions, arguments, unbraced bodies, switch sections, lambdas and expression bodies, " +
                "indexer or member targets) keep the statement as C# interop",
            Workaround = "Assign to the variable in its own statement, then use the variable"
        },
        // #1633 / #1632: an assignment, ++ or -- whose evaluation order a hoist could change.
        ["compound-assignment-order"] = new FeatureInfo
        {
            Name = "compound-assignment-order",
            Support = SupportLevel.NotSupported,
            Description = "Assignments, compound assignments, ++ and -- convert natively with C#'s order: the target's receiver and arguments run first and once, " +
                "then a compound read, then the right-hand side. A receiver or argument that would run twice or after hoisted statements is bound to a temp. " +
                "Shapes that cannot keep that order stay C# interop: a struct receiver that would need a temp, a postfix ++/-- whose hoist would pass an earlier read " +
                "of the same variable or an earlier call, and a do-while condition, catch filter or switch-expression guard that would need hoisted statements",
            Workaround = "Evaluate the receiver, index or right-hand side into a local in its own statement first"
        },
        // #1634: C# casts a compound result back to the target type (`b = (byte)(b + 10)`).
        ["compound-assignment-narrowing"] = new FeatureInfo
        {
            Name = "compound-assignment-narrowing",
            Support = SupportLevel.NotSupported,
            Description = "A compound assignment or ++/-- whose result C# narrows implicitly converts with an explicit cast for built-in numeric and char targets. " +
                "Other narrowed targets (a nullable small integer, for which Calor's cast would drop the ?) stay C# interop",
            Workaround = "Write the assignment with an explicit cast, as in b = (byte)(b + 10)"
        },
        // #1574 / #1573: Calor writes C#'s `default` and a member named @default the same way.
        ["default-member-collision"] = new FeatureInfo
        {
            Name = "default-member-collision",
            Support = SupportLevel.NotSupported,
            Description = "A default value (int x;, default, default(T)) where a symbol named default is in scope, or declared at any accessibility " +
                "in a containing or base type, keeps its statement as C# interop, because Calor's default would read that member",
            Workaround = "Rename the member named default, or initialize the variable with an explicit value"
        },
        ["unsupported-switch-label"] = new FeatureInfo
        {
            Name = "unsupported-switch-label",
            Support = SupportLevel.NotSupported,
            Description = "Switch label kind (e.g. pattern case label) is not convertible; the containing member is preserved as converter-owned C# interop (never broadened to a wildcard)",
            Workaround = "Rewrite as a constant case label or if/else chain, or let the converter preserve the original C# member"
        },
        ["unsupported-pattern-operator"] = new FeatureInfo
        {
            Name = "unsupported-pattern-operator",
            Support = SupportLevel.NotSupported,
            Description = "Relational/binary pattern operator has no Calor mapping; the containing member is preserved as converter-owned C# interop (never defaulted to ==/&&)",
            Workaround = "Rewrite the pattern with supported operators, or let the converter preserve the original C# member"
        },
        ["unsupported-prefix-operator"] = new FeatureInfo
        {
            Name = "unsupported-prefix-operator",
            Support = SupportLevel.NotSupported,
            Description = "Built-in numeric unary + converts through a native cast preserving numeric promotion and nullable lifting. User-defined, dynamic or unresolved unary + is preserved as converter-owned C# interop (never dropped or substituted with negation)",
            Workaround = "Keep user-defined or unresolved unary + as C# interop"
        },
        ["unsupported-slice-subpattern"] = new FeatureInfo
        {
            Name = "unsupported-slice-subpattern",
            Support = SupportLevel.NotSupported,
            Description = "A list-pattern slice carrying an inner sub-pattern (e.g. ..[1,2]) constrains the remaining elements; it is preserved as converter-owned C# interop (never broadened by dropping the sub-pattern)",
            Workaround = "Match the remaining elements explicitly, or let the converter preserve the original C# member"
        },
        ["type-pattern"] = new FeatureInfo
        {
            Name = "type-pattern",
            Support = SupportLevel.Full,
            Description = "Type-test and typed-declaration patterns (case Type: / case Type name:) are represented natively via TypePatternNode, preserving the runtime type test and binding"
        },
        ["char-literal-surrogate"] = new FeatureInfo
        {
            Name = "char-literal-surrogate",
            Support = SupportLevel.Full,
            Description = "Lone-surrogate char literals round-trip as escaped UTF-16 code units in single-quoted Calor literals"
        },
        ["generic-delegate"] = new FeatureInfo
        {
            Name = "generic-delegate",
            Support = SupportLevel.NotSupported,
            Description = "Generic delegate declarations are preserved verbatim as counted converter-owned C# interop so type parameters and constraints remain exact",
            Workaround = "Use Func<>/Action<> or let the converter preserve the original C# delegate"
        },
        ["conversion-error"] = new FeatureInfo
        {
            Name = "conversion-error",
            Support = SupportLevel.NotSupported,
            Description = "The converter crashed on this construct; the containing statement/member is preserved as converter-owned C# interop",
            Workaround = "Simplify the construct or let the converter preserve the original C# statement/member"
        },

        // Fallback features (for explain mode)
        ["unknown-expression"] = new FeatureInfo
        {
            Name = "unknown-expression",
            Support = SupportLevel.NotSupported,
            Description = "Unknown or unsupported expression syntax",
            Workaround = "Review and manually convert the expression"
        },
        ["unknown-literal"] = new FeatureInfo
        {
            Name = "unknown-literal",
            Support = SupportLevel.NotSupported,
            Description = "Unknown or unsupported literal type",
            Workaround = "Use a supported literal type"
        },
        ["complex-is-pattern"] = new FeatureInfo
        {
            Name = "complex-is-pattern",
            Support = SupportLevel.Partial,
            Description = "Simple is-pattern checks and declaration patterns convert natively; property and positional patterns preserve C# to retain evaluation and binding semantics"
        },
        ["collection-spread"] = new FeatureInfo
        {
            Name = "collection-spread",
            Support = SupportLevel.Partial,
            Description = "A single array spread into an array converts natively; other spreads preserve C# and its enumeration order"
        },
        ["collection-spread-mixed"] = new FeatureInfo
        {
            Name = "collection-spread-mixed",
            Support = SupportLevel.Partial,
            Description = "Mixed collection spreads preserve C# to retain enumeration and element evaluation order"
        },
        ["implicit-new-with-args"] = new FeatureInfo
        {
            Name = "implicit-new-with-args",
            Support = SupportLevel.Partial,
            Description = "Target-typed new expressions are supported but type inference uses 'object' placeholder when target type cannot be determined"
        },
        ["binary pattern (and/or)"] = new FeatureInfo
        {
            Name = "binary pattern (and/or)",
            Support = SupportLevel.Full,
            Description = "Pattern combinators (and/or) are converted to AndPatternNode/OrPatternNode"
        },
        ["unary pattern (not)"] = new FeatureInfo
        {
            Name = "unary pattern (not)",
            Support = SupportLevel.Full,
            Description = "Negated patterns (not) are converted to NegatedPatternNode"
        },
        ["unknown-pattern"] = new FeatureInfo
        {
            Name = "unknown-pattern",
            Support = SupportLevel.NotSupported,
            Description = "Unrecognized pattern syntax",
            Workaround = "Simplify pattern or use if-else with explicit conditions"
        },
        ["complex-recursive-pattern"] = new FeatureInfo
        {
            Name = "complex-recursive-pattern",
            Support = SupportLevel.Full,
            Description = "Property patterns and positional patterns are fully supported including nested patterns"
        },
        ["postfix-operator"] = new FeatureInfo
        {
            Name = "postfix-operator",
            Support = SupportLevel.Full,
            Description = "Postfix i++/i-- is supported via hoisting strategy — original value is preserved in a temp variable"
        },
        ["default-parameter"] = new FeatureInfo
        {
            Name = "default-parameter",
            Support = SupportLevel.Full,
            Description = "Default parameter values are retained on parameter declarations"
        },

        // Issue #325: Language gap features
        ["parallel"] = new FeatureInfo
        {
            Name = "parallel",
            Support = SupportLevel.Full,
            Description = "Parallel.For/ForEach/Invoke are converted as method calls"
        },
        ["plinq"] = new FeatureInfo
        {
            Name = "plinq",
            Support = SupportLevel.Full,
            Description = "PLINQ .AsParallel() chains are converted as method calls"
        },
        ["com-interop"] = new FeatureInfo
        {
            Name = "com-interop",
            Support = SupportLevel.Full,
            Description = "COM attributes ([ComImport], [Guid]) are preserved"
        },
        ["extern-method"] = new FeatureInfo
        {
            Name = "extern-method",
            Support = SupportLevel.Full,
            Description = "Extern methods with [DllImport] are fully supported"
        },
        ["dllimport"] = new FeatureInfo
        {
            Name = "dllimport",
            Support = SupportLevel.Full,
            Description = "[DllImport] attribute for P/Invoke is fully supported"
        },
        ["tuple-type"] = new FeatureInfo
        {
            Name = "tuple-type",
            Support = SupportLevel.Full,
            Description = "Tuple types in signatures like (int, string) are mapped"
        },
        ["tuple-literal"] = new FeatureInfo
        {
            Name = "tuple-literal",
            Support = SupportLevel.Full,
            Description = "Tuple literals (a, b) are fully supported"
        },
        ["tuple-deconstruction"] = new FeatureInfo
        {
            Name = "tuple-deconstruction",
            Support = SupportLevel.Partial,
            Description = "Flat identifier tuple assignments and certified scalar declarations stay atomic; other declarations, complex operands and expression-valued assignments use counted C# interop to preserve evaluation order and Deconstruct semantics"
        },
        ["span"] = new FeatureInfo
        {
            Name = "span",
            Support = SupportLevel.Full,
            Description = "Span<T> and ReadOnlySpan<T> types are supported"
        },
        ["memory"] = new FeatureInfo
        {
            Name = "memory",
            Support = SupportLevel.Full,
            Description = "Memory<T> and ReadOnlyMemory<T> types are supported"
        },
        ["multidim-array"] = new FeatureInfo
        {
            Name = "multidim-array",
            Support = SupportLevel.Full,
            Description = "Rectangular arrays (int[,], int[,,]) convert natively: sized creation, nested initializer rows, element " +
                "access, and new[,] of a known type. new[,] of an unknown type, and an element that cannot be written in place " +
                "(a collection initializer or a multi-line element, array-element-block), are preserved as C#"
        },

        // Dependent Types
        ["refinement-type"] = new FeatureInfo
        {
            Name = "refinement-type",
            Support = SupportLevel.Full,
            Description = "Refinement-type nodes define base types constrained by predicates; erased to base types in C#"
        },
        ["proof-obligation"] = new FeatureInfo
        {
            Name = "proof-obligation",
            Support = SupportLevel.Full,
            Description = "Proof-obligation nodes declare conditions to be verified; emitted as comments or runtime checks"
        },
        ["indexed-type"] = new FeatureInfo
        {
            Name = "indexed-type",
            Support = SupportLevel.Full,
            Description = "Indexed-type nodes define size-parameterized types for bounds checking; erased to base types in C#"
        },
        ["index-bounds"] = new FeatureInfo
        {
            Name = "index-bounds",
            Support = SupportLevel.Full,
            Description = "Index bounds obligations verify array/list accesses are within bounds using Z3"
        },

        // Newtonsoft.Json gap features
        ["notnull-constraint"] = new FeatureInfo
        {
            Name = "notnull-constraint",
            Support = SupportLevel.Full,
            Description = "notnull type constraint supported via TypeConstraintKind.NotNull"
        },
        ["explicit-interface"] = new FeatureInfo
        {
            Name = "explicit-interface",
            Support = SupportLevel.Full,
            Description = "Explicit interface implementations (methods, properties, indexers and events) are preserved as member C# interop with their IInterface. qualifier"
        },
        ["verbatim-identifier"] = new FeatureInfo
        {
            Name = "verbatim-identifier",
            Support = SupportLevel.Full,
            Description = "C# @keyword identifiers retain @ escaping in Calor"
        },
        ["pragma"] = new FeatureInfo
        {
            Name = "pragma",
            Support = SupportLevel.Partial,
            Description = "#pragma directives, including warning disable/restore and checksum, use an explicit source-ordered directive node",
            Workaround = "Embedded placements that cannot be structurally owned preserve their enclosing C# boundary"
        },
        ["conditional-using"] = new FeatureInfo
        {
            Name = "conditional-using",
            Support = SupportLevel.Full,
            Description = "Using directives inside #if blocks are represented inside conditional-compilation nodes"
        },
        ["nullable-directive"] = new FeatureInfo
        {
            Name = "nullable-directive",
            Support = SupportLevel.NotSupported,
            Description = "#nullable directives use an explicit source-ordered directive node when their boundary is modeled",
            Workaround = "Unmodeled embedded placement preserves the enclosing C# boundary"
        },
        ["warning-directive"] = new FeatureInfo
        {
            Name = "warning-directive",
            Support = SupportLevel.NotSupported,
            Description = "#warning directives use an explicit source-ordered directive node and retain compiler warning behavior",
            Workaround = "Unmodeled embedded placement preserves the enclosing C# boundary"
        },
        ["error-directive"] = new FeatureInfo
        {
            Name = "error-directive",
            Support = SupportLevel.NotSupported,
            Description = "#error directives use an explicit source-ordered directive node; active errors remain honest compilation failures",
            Workaround = "Resolve active compiler errors in the selected configuration"
        },
        ["line-directive"] = new FeatureInfo
        {
            Name = "line-directive",
            Support = SupportLevel.NotSupported,
            Description = "#line directives are preserved verbatim in source order",
            Workaround = "Preserve the complete compilation unit to retain exact line mapping"
        },

        // Conversion gap fixes
        ["anonymous-method"] = new FeatureInfo
        {
            Name = "anonymous-method",
            Support = SupportLevel.Full,
            Description = "C# delegate { } anonymous methods are converted to Calor lambda expressions"
        },
        ["ref-expression"] = new FeatureInfo
        {
            Name = "ref-expression",
            Support = SupportLevel.Full,
            Description = "ref expressions never convert natively: members with ref locals, ref returns (block or expression " +
                "bodied), conditional refs or ref assignments are preserved as C#, with a ref-parameter warning"
        },
        ["typed-reference"] = new FeatureInfo
        {
            Name = "typed-reference",
            Support = SupportLevel.NotSupported,
            Description = "__makeref, __refvalue and __reftype preserve the complete containing C# member",
            Workaround = "Keep typed-reference operations in C#; preservation does not provide native effect enforcement"
        },
        ["varargs"] = new FeatureInfo
        {
            Name = "varargs",
            Support = SupportLevel.NotSupported,
            Description = "__arglist signatures and expressions preserve the complete containing C# member",
            Workaround = "Keep CLR varargs in C#; preservation does not provide native effect enforcement"
        },
        ["global-qualified-name"] = new FeatureInfo
        {
            Name = "global-qualified-name",
            Support = SupportLevel.Full,
            Description = "global:: qualified names are converted to unqualified references"
        },
        ["implicit-element-access"] = new FeatureInfo
        {
            Name = "implicit-element-access",
            Support = SupportLevel.Full,
            Description = "Implicit element access (['key'] in initializers) is converted to index access"
        },
        ["var-pattern"] = new FeatureInfo
        {
            Name = "var-pattern",
            Support = SupportLevel.Full,
            Description = "var patterns (is var name, is var (a, b)) converted with variable hoisting"
        },
    };

    /// <summary>
    /// Gets the support info for a feature.
    /// </summary>
    public static FeatureInfo? GetFeatureInfo(string featureName)
    {
        return Features.TryGetValue(featureName, out var info) ? info : null;
    }

    /// <summary>
    /// A required unsupported C# semantic detected before native conversion.
    /// </summary>
    public sealed record SyntaxCapabilityDetection(
        string FeatureName,
        string SyntaxKind,
        int Line,
        int Column,
        int SpanStart,
        int SpanLength);

    internal enum PreservationDecisionKind
    {
        StillRequired,
        NowNative,
        UnknownOrMismatch,
        InsufficientContext,
        ChangedBoundary
    }

    internal sealed record PreservationDecision(
        PreservationDecisionKind Kind,
        string Explanation,
        string? RequiredFeature = null);

    // Producer keys, not support levels or evidence that a marker is applicable.
    // These require semantic, conditional-ownership or failed-pipeline context.
    private static readonly IReadOnlySet<string> ContextualPreservationReasons =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "alias-qualified-value", "array-element-block", "async-return-signature", "attributes",
            "checked-block", "class", "class-unresolved-base-kind", "collection-expression", "compilation-unit-attribute",
            "compilation-unit-using-ordering", "compiler-directive-placement",
            "complex-declaration", "complex-is-pattern", "complex-recursive-pattern",
            "compound-assignment-narrowing", "compound-assignment-order",
            "conditional-access-shape", "conditional-declaration-header",
            "conditional-delegate-placement", "conditional-enum-member",
            "conditional-enum-placement", "conditional-expression-fragment",
            "conditional-expression-hoisting", "conditional-interface-member",
            "conditional-interface-placement", "conditional-top-level-statement",
            "conditional-type-placement", "conditional-unmodeled-placement",
            "conversion-error", "csharp-script", "default-expression", "default-lambda-parameter", "default-member-collision",
            "delegate", "dictionary-initializer", "embedded-assignment", "enum", "event-definition",
            "event-subscription", "pointer", "stackalloc",
            "explicit-interface", "extern-alias", "foreach-collection-order", "in-parameter",
            "initializer-interop", "interface", "iterator-accessor",
            "labeled-statement", "line-directive", "linq-query", "local-function",
            "multidim-array", "named-argument", "namespace-topology", "null-forgiving-expression", "out-parameter",
            "out-var", "partial-property", "post-validation-fallback", "postfix-operator",
            "preprocessor-disabled", "preprocessor-member", "preprocessor-ownership-fallback",
            "preprocessor-unparsed-remainder", "record-base-argument-metadata",
            "record-conditional-members", "record-nested-declaration", "record-unresolved-base-kind",
            "ref-parameter", "string-interpolation-formattable-constant",
            "string-interpolation-handler", "string-interpolation-hole", "struct",
            "symbol-directive", "top-level-directive-ordering", "unknown-expression",
            "unknown-literal", "unknown-pattern", "unsupported-binary-operator",
            "unsupported-compound-assignment", "unsupported-initializer",
            "unsupported-pattern-operator", "unsupported-prefix-operator",
            "unsupported-slice-subpattern", "unsupported-switch-label", "untyped-block-lambda",
            "using-declaration", "whole-file-preservation", "updated-memory-safety"
        };

    private static readonly IReadOnlySet<string> SyntaxDerivedPreservationReasons =
        Enum.GetValues<SyntaxKind>()
            .Where(kind => kind.ToString().EndsWith("Declaration", StringComparison.Ordinal))
            .SelectMany(kind => new[] { GetMemberFallbackFeature(kind), "record-member-" + kind })
            .Concat(Enum.GetValues<SyntaxKind>()
                .Where(kind => kind.ToString().EndsWith("Statement", StringComparison.Ordinal))
                .Select(GetStatementFallbackFeature))
            .Concat(["incompletemember", "record-member-IncompleteMember"])
            .ToHashSet(StringComparer.Ordinal);

    internal static bool IsKnownPreservationReason(string featureName)
        => ContextualPreservationReasons.Contains(featureName)
            || SyntaxCapabilityClassifier.RequiredUnsupportedFeatures.Contains(featureName)
            || featureName is "record-struct" or "record-partial"
                or "record-positional-parameter-metadata" or "unsafe" or "for" or "tuple-deconstruction"
            || featureName is "binary pattern (and)" or "binary pattern (or)"
            || SyntaxDerivedPreservationReasons.Contains(featureName);

    internal static PreservationDecision AssessUsingDeclaration(SyntaxNode boundary, ConversionResult replay)
    {
        var declarations = boundary.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
            .Where(local => local.UsingKeyword.IsKind(SyntaxKind.UsingKeyword)).ToArray();
        if (declarations.Length == 0 || declarations.Any(local => !local.AwaitKeyword.IsKind(SyntaxKind.None))
            || boundary.SyntaxTree.GetRoot().ContainsDiagnostics || boundary.ContainsDirectives)
            return new(PreservationDecisionKind.InsufficientContext, "No unconditional synchronous using declaration.");

        if (!replay.Success || replay.CalorSource == null || replay.HasErrors
            || replay.Losses.Any(loss => loss.IsSemanticLoss)
            || replay.Context.EmittedPreservations.Any(item =>
                item.Boundary == null || item.Boundary.Span.IntersectsWith(boundary.Span)))
            return new(PreservationDecisionKind.StillRequired, "The member did not convert cleanly.");

        // The emitter must have visited each lowered declaration at its original
        // coordinates. A removed guard or a native using in another method is not proof.
        return declarations.All(local => replay.Context.EmittedUsings.Contains((local.SpanStart, local.Span.Length)))
            ? new(PreservationDecisionKind.NowNative,
                "The 'using-declaration' preservation reason no longer applies. Run calor migrate on the original C# to refresh this block.")
            : new(PreservationDecisionKind.InsufficientContext, "Native lowering was not established.");
    }

    /// <summary>
    /// Rechecks an existing pure guard at caller-resolved original syntax, not at
    /// a reparsed payload. This is not marker authentication or a complete native
    /// conversion query. NowNative requires that separate query; a missing guard
    /// never establishes it.
    /// </summary>
    internal static PreservationDecision AssessPreservation(
        string? featureName,
        SyntaxNode? originalGuardNode,
        SyntaxNode? originalBoundary)
    {
        const string guidance = "Resolve the exact original C# context and run calor convert; do not edit reason markers.";
        if (string.IsNullOrWhiteSpace(featureName) || !IsKnownPreservationReason(featureName))
            return new(PreservationDecisionKind.UnknownOrMismatch, $"Unknown preservation reason. {guidance}");
        if (originalGuardNode == null || originalBoundary == null)
            return new(PreservationDecisionKind.InsufficientContext, $"Original syntax and boundary are required. {guidance}");
        if (!ReferenceEquals(originalGuardNode.SyntaxTree, originalBoundary.SyntaxTree)
            || originalGuardNode.SyntaxTree.GetRoot() is not CompilationUnitSyntax root
            || !originalGuardNode.AncestorsAndSelf().Any(node => ReferenceEquals(node, originalBoundary)))
        {
            return new(PreservationDecisionKind.InsufficientContext,
                $"Original syntax and boundary must have the same enclosing source tree and owner. {guidance}");
        }
        if (root.ContainsDiagnostics || root.ContainsDirectives
            || root.AttributeLists.Count > 0 || root.Externs.Count > 0
            || root.SyntaxTree.Options.Kind == SourceCodeKind.Script
            || CSharpToCalorConverter.RequiresWholeFileNamespaceInterop(root))
        {
            return new(PreservationDecisionKind.InsufficientContext,
                $"Parse, conditional or whole-unit preservation context needs revalidation. {guidance}");
        }
        foreach (var owner in originalGuardNode.Ancestors().OfType<TypeDeclarationSyntax>())
        {
            if (SyntaxCapabilityClassifier.FindDeclaredTypeModifier(owner) is { } ownerRequirement)
                return new(PreservationDecisionKind.ChangedBoundary,
                    $"The enclosing declaration has a required preservation guard. {guidance}",
                    ownerRequirement.FeatureName);
            if (owner is RecordDeclarationSyntax || owner.Modifiers.Any(SyntaxKind.UnsafeKeyword))
                return new(PreservationDecisionKind.InsufficientContext,
                    $"The enclosing record or unsafe declaration needs its own conversion context. {guidance}");
        }

        string? requiredFeature;
        if (originalGuardNode is RecordDeclarationSyntax record
            && featureName is "record-struct" or "file-scoped-type" or "record-partial"
                or "unsafe" or "record-positional-parameter-metadata" or "closed-hierarchy")
        {
            if (record.Parent is TypeDeclarationSyntax)
                return new(PreservationDecisionKind.InsufficientContext,
                    $"Nested records require their enclosing member context. {guidance}");
            requiredFeature = GetRecordHeaderPreservationFeature(record);
        }
        else if (originalGuardNode is ForStatementSyntax loop
            && featureName is "for" or "tuple-deconstruction")
        {
            var callable = loop.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
            if (callable == null
                || callable.ParameterList.Parameters.Any(parameter => parameter.Modifiers.Count > 0)
                || callable.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Any()
                || loop.Ancestors().TakeWhile(node => !ReferenceEquals(node, callable))
                    .OfType<AnonymousFunctionExpressionSyntax>().Any()
                || callable.Modifiers.Any(SyntaxKind.AsyncKeyword)
                || callable.Modifiers.Any(SyntaxKind.UnsafeKeyword))
            {
                return new(PreservationDecisionKind.InsufficientContext,
                    $"The enclosing callable needs semantic and local-function preflight context. {guidance}");
            }
            if (SyntaxCapabilityClassifier.FindFirst(callable) is { } enclosingRequirement)
                return new(PreservationDecisionKind.ChangedBoundary,
                    $"The enclosing member has a required preservation guard. {guidance}",
                    enclosingRequirement.FeatureName);
            if (callable.Body is { } body && FindBlockByReferencePreservation(body) != null)
                return new(PreservationDecisionKind.ChangedBoundary,
                    $"The enclosing block requires by-reference preservation before loop conversion. {guidance}",
                    "ref-parameter");
            requiredFeature = GetForHeaderPreservationFeature(loop);
            if (requiredFeature == null)
                return new(PreservationDecisionKind.InsufficientContext,
                    $"Other loop preservation decisions need semantic and evaluation-order context. {guidance}");
        }
        else if (ContextualPreservationReasons.Contains(featureName)
            || !SyntaxCapabilityClassifier.RequiredUnsupportedFeatures.Contains(featureName))
        {
            return new(PreservationDecisionKind.InsufficientContext,
                $"This producer reason needs its original semantic, ownership or validation context. {guidance}");
        }
        else
        {
            if (originalGuardNode is MethodDeclarationSyntax or ConstructorDeclarationSyntax
                && originalGuardNode.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Any())
            {
                return new(PreservationDecisionKind.InsufficientContext,
                    $"Member preflight depends on the local-function conversion decision. {guidance}");
            }
            requiredFeature = originalGuardNode switch
            {
                InterfaceDeclarationSyntax declaration =>
                    SyntaxCapabilityClassifier.FindUnsupportedInterface(declaration)?.FeatureName,
                UnionDeclarationSyntax when featureName == "union" => "union",
                ExtensionBlockDeclarationSyntax extension when featureName == "extension-indexer" =>
                    SyntaxCapabilityClassifier.FindFirst(extension)?.FeatureName,
                BaseTypeDeclarationSyntax declaration when featureName is "file-scoped-type" or "ref-struct" or "closed-hierarchy" =>
                    SyntaxCapabilityClassifier.FindDeclaredTypeModifier(declaration)?.FeatureName,
                DelegateDeclarationSyntax declaration =>
                    SyntaxCapabilityClassifier.FindFirst(declaration)?.FeatureName,
                MemberDeclarationSyntax member when member.Parent is InterfaceDeclarationSyntax =>
                    SyntaxCapabilityClassifier.GetUnsupportedInterfaceFeature(member),
                MethodDeclarationSyntax or ConstructorDeclarationSyntax
                    when !originalGuardNode.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Any() =>
                    SyntaxCapabilityClassifier.FindFirst(originalGuardNode)?.FeatureName,
                GlobalStatementSyntax global =>
                    SyntaxCapabilityClassifier.FindFirst(global.Statement)?.FeatureName,
                _ => null
            };
        }

        if (requiredFeature != featureName && featureName == "interface-member")
            return new(PreservationDecisionKind.InsufficientContext,
                $"This reason can also come from interface-member rescue; its failed conversion context is required. {guidance}");
        if (requiredFeature != featureName)
            return new(PreservationDecisionKind.UnknownOrMismatch,
                $"The original guard does not establish this reason; native support is not proven. {guidance}",
                requiredFeature);
        if (!ReferenceEquals(originalGuardNode, originalBoundary))
            return new(PreservationDecisionKind.ChangedBoundary,
                $"The guard's source boundary differs from the mapped preserved boundary. {guidance}",
                requiredFeature);
        return new(PreservationDecisionKind.StillRequired,
            "The existing pure converter guard still requires preservation at this original boundary.",
            requiredFeature);
    }

    internal static string? GetRecordHeaderPreservationFeature(RecordDeclarationSyntax node)
    {
        if (node.Modifiers.Any(SyntaxKind.ClosedKeyword))
            return "closed-hierarchy";
        if (node.Modifiers.Any(SyntaxKind.FileKeyword))
            return "file-scoped-type";
        if (node.Modifiers.Any(SyntaxKind.PartialKeyword))
            return "record-partial";
        if (node.Modifiers.Any(SyntaxKind.UnsafeKeyword))
            return "unsafe";
        return node.ParameterList?.Parameters.Any(parameter =>
            parameter.AttributeLists.Count > 0 || parameter.Modifiers.Count > 0) == true
                ? "record-positional-parameter-metadata"
                : null;
    }

    internal static string? GetForHeaderPreservationFeature(ForStatementSyntax node)
    {
        if (node.Initializers.Concat(node.Incrementors)
            .Any(expression => expression.DescendantNodesAndSelf()
                .OfType<AssignmentExpressionSyntax>().Any(IsTupleAssignment))
            || node.Condition?.DescendantNodesAndSelf()
                .OfType<AssignmentExpressionSyntax>().Any(IsTupleAssignment) == true)
            return "tuple-deconstruction";
        return node.Declaration?.Type is RefTypeSyntax
            || node.ChildNodes().Where(part => part != node.Statement)
                .SelectMany(part => part.DescendantNodesAndSelf())
                .Any(part => part is DeclarationExpressionSyntax or SingleVariableDesignationSyntax)
                ? "for"
                : null;
    }

    internal static bool IsTupleAssignment(AssignmentExpressionSyntax assignment)
        => assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
            && (assignment.Left is TupleExpressionSyntax
                || assignment.Left is DeclarationExpressionSyntax
                {
                    Designation: ParenthesizedVariableDesignationSyntax
                });

    internal static SyntaxNode? FindBlockByReferencePreservation(BlockSyntax block)
        => block.DescendantNodes().FirstOrDefault(node =>
            node is RefExpressionSyntax or RefTypeSyntax
            || node is ParameterSyntax parameter && parameter.Parent?.Parent is AnonymousFunctionExpressionSyntax
                && IsByReferenceParameter(parameter)
            || node is ArgumentSyntax { RefKindKeyword.RawKind: not (int)SyntaxKind.None } argument
                && argument.Parent?.Parent is not InvocationExpressionSyntax);

    internal static bool IsByReferenceParameter(ParameterSyntax parameter)
        => parameter.Modifiers.Any(modifier =>
            modifier.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword);

    internal static string GetMemberFallbackFeature(SyntaxKind kind)
        => kind.ToString().Replace("Declaration", "").Replace("Syntax", "").ToLowerInvariant();

    internal static string GetStatementFallbackFeature(SyntaxKind kind)
        => kind.ToString().Replace("Statement", "").ToLowerInvariant();

    /// <summary>
    /// Central classifier for syntax whose semantics require exact C# interop
    /// preservation rather than native Calor conversion.
    /// </summary>
    public static class SyntaxCapabilityClassifier
    {
        internal static ExpressionSyntax? OverflowReturn(CheckedStatementSyntax statement)
        {
            if (statement.ContainsDirectives ||
                statement.Block.Statements is not [ReturnStatementSyntax { Expression: { } value }])
                return null;

            // Removing the braces must not widen a variable's scope or apply the
            // overflow context to a separately evaluated function body.
            return value.DescendantNodesAndSelf().Any(node => node is VariableDesignationSyntax
                or AnonymousFunctionExpressionSyntax or QueryExpressionSyntax or RefExpressionSyntax
                or AssignmentExpressionSyntax || IsUpdate(node))
                ? null : value;
        }

        internal static bool IsUpdate(SyntaxNode node) => node.Kind() is
            SyntaxKind.PreIncrementExpression or SyntaxKind.PostIncrementExpression
            or SyntaxKind.PreDecrementExpression or SyntaxKind.PostDecrementExpression;

        /// <summary>The syntax features this classifier guarantees to detect.</summary>
        public static IReadOnlySet<string> RequiredUnsupportedFeatures { get; } =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "await-foreach",
                "await-using",
                "union",
                "closed-hierarchy",
                "collection-expression-arguments",
                "extension-indexer",
                "labeled-loop-jump",
                "standalone-block",
                "ref-struct",
                "file-scoped-type",
                "scoped-parameter",
                "interface-semantics",
                "interface-method-semantics",
                "interface-property-semantics",
                "interface-indexer-semantics",
                "interface-member",
                "delegate-semantics",
                "typed-reference",
                "varargs"
            };

        /// <summary>
        /// Detects required unsupported semantics in source order. Callers choose
        /// the syntax boundary to inspect so preservation occurs at the correct
        /// lifetime or contract boundary.
        /// </summary>
        public static IReadOnlyList<SyntaxCapabilityDetection> Detect(SyntaxNode node)
        {
            var detections = new List<SyntaxCapabilityDetection>();

            foreach (var current in node.DescendantNodesAndSelf())
            {
                switch (current)
                {
                    case UnionDeclarationSyntax:
                        Add(detections, current, "union");
                        break;
                    case WithElementSyntax:
                        Add(detections, current, "collection-expression-arguments");
                        break;
                    case ExtensionBlockDeclarationSyntax extension when extension.Members.Any(m => m is IndexerDeclarationSyntax):
                        Add(detections, current, "extension-indexer");
                        break;
                    case BreakStatementSyntax { Name: not null } or ContinueStatementSyntax { Name: not null }:
                        Add(detections, current, "labeled-loop-jump");
                        break;
                    case MakeRefExpressionSyntax or RefValueExpressionSyntax or RefTypeExpressionSyntax:
                        Add(detections, current, "typed-reference");
                        break;
                    case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.ArgListExpression):
                        Add(detections, literal, "varargs");
                        break;
                    case ParameterSyntax parameter when parameter.Identifier.IsKind(SyntaxKind.ArgListKeyword):
                        Add(detections, parameter, "varargs");
                        break;
                    case InterfaceDeclarationSyntax interfaceDeclaration:
                        AddTypeModifierDetection(interfaceDeclaration, detections);
                        if (!IsRepresentableInterfaceDeclaration(interfaceDeclaration))
                        {
                            Add(
                                detections,
                                interfaceDeclaration,
                                "interface-semantics");
                        }
                        foreach (var member in interfaceDeclaration.Members)
                        {
                            var feature = GetUnsupportedInterfaceFeature(member);
                            if (feature != null)
                                Add(detections, member, feature);
                        }
                        break;
                    case BaseTypeDeclarationSyntax typeDeclaration:
                        AddTypeModifierDetection(typeDeclaration, detections);
                        break;
                    case DelegateDeclarationSyntax delegateDeclaration:
                        if (delegateDeclaration.Modifiers.Any(SyntaxKind.FileKeyword))
                            Add(detections, delegateDeclaration, "file-scoped-type");
                        if (!IsRepresentableDelegate(delegateDeclaration))
                            Add(detections, delegateDeclaration, "delegate-semantics");
                        break;
                    case ForEachStatementSyntax forEach
                        when !forEach.AwaitKeyword.IsKind(SyntaxKind.None):
                        Add(detections, forEach, "await-foreach");
                        break;
                    case ForEachVariableStatementSyntax forEachVariable
                        when !forEachVariable.AwaitKeyword.IsKind(SyntaxKind.None):
                        Add(detections, forEachVariable, "await-foreach");
                        break;
                    case UsingStatementSyntax usingStatement
                        when !usingStatement.AwaitKeyword.IsKind(SyntaxKind.None):
                        Add(detections, usingStatement, "await-using");
                        break;
                    case LocalDeclarationStatementSyntax declaration
                        when !declaration.UsingKeyword.IsKind(SyntaxKind.None)
                            && !declaration.AwaitKeyword.IsKind(SyntaxKind.None):
                        Add(detections, declaration, "await-using");
                        break;
                    case ParameterSyntax parameter
                        when parameter.Modifiers.Any(SyntaxKind.ScopedKeyword):
                        Add(detections, parameter, "scoped-parameter");
                        break;
                    case BlockSyntax block
                        when block.Parent is BlockSyntax or GlobalStatementSyntax:
                        Add(detections, block, "standalone-block");
                        break;
                }
            }

            return detections
                .DistinctBy(item => (item.FeatureName, item.SpanStart))
                .OrderBy(item => item.SpanStart)
                .ToList();
        }

        /// <summary>Returns the first required unsupported semantic, if any.</summary>
        public static SyntaxCapabilityDetection? FindFirst(SyntaxNode node)
            => Detect(node).FirstOrDefault();

        /// <summary>
        /// Detects unsupported modifiers applied to this declaration only, without
        /// attributing unsupported nested types to their containing type.
        /// </summary>
        public static SyntaxCapabilityDetection? FindDeclaredTypeModifier(
            BaseTypeDeclarationSyntax declaration)
        {
            var detections = new List<SyntaxCapabilityDetection>();
            AddTypeModifierDetection(declaration, detections);
            return detections.FirstOrDefault();
        }

        /// <summary>
        /// Returns the first unsupported interface declaration or member semantic.
        /// </summary>
        public static SyntaxCapabilityDetection? FindUnsupportedInterface(
            InterfaceDeclarationSyntax declaration)
        {
            var modifier = FindDeclaredTypeModifier(declaration);
            if (modifier != null)
                return modifier;
            if (!IsRepresentableInterfaceDeclaration(declaration))
                return CreateDetection(declaration, "interface-semantics");
            return FindFirst(declaration);
        }

        private static void AddTypeModifierDetection(
            BaseTypeDeclarationSyntax declaration,
            ICollection<SyntaxCapabilityDetection> detections)
        {
            if (declaration.Modifiers.Any(SyntaxKind.FileKeyword))
                Add(detections, declaration, "file-scoped-type");
            if (declaration.Modifiers.Any(SyntaxKind.ClosedKeyword))
                Add(detections, declaration, "closed-hierarchy");
            if (declaration is StructDeclarationSyntax
                && declaration.Modifiers.Any(SyntaxKind.RefKeyword))
            {
                Add(detections, declaration, "ref-struct");
            }
        }

        internal static string? GetUnsupportedInterfaceFeature(
            MemberDeclarationSyntax member)
            => member switch
            {
                MethodDeclarationSyntax method
                    when !IsRepresentableInterfaceMethod(method)
                    => "interface-method-semantics",
                PropertyDeclarationSyntax property
                    when !IsRepresentableInterfaceProperty(property)
                    => "interface-property-semantics",
                IndexerDeclarationSyntax indexer
                    when !IsRepresentableInterfaceIndexer(indexer)
                    => "interface-indexer-semantics",
                MethodDeclarationSyntax or PropertyDeclarationSyntax
                    or IndexerDeclarationSyntax => null,
                RecordDeclarationSyntax => "record-nested-declaration",
                _ => "interface-member"
            };

        internal static bool IsRepresentableInterfaceMethod(
            MethodDeclarationSyntax method)
            => method.Body == null
                && method.ExpressionBody == null
                && method.SemicolonToken.IsKind(SyntaxKind.SemicolonToken)
                && method.ExplicitInterfaceSpecifier == null
                && method.ReturnType is not RefTypeSyntax
                && HasOnlyAbstractPublicModifiers(method.Modifiers);

        internal static bool IsRepresentableInterfaceProperty(
            PropertyDeclarationSyntax property)
            => property.ExpressionBody == null
                && property.Initializer == null
                && property.ExplicitInterfaceSpecifier == null
                && property.AccessorList != null
                && property.AccessorList.Accessors.All(accessor =>
                    accessor.Body == null
                    && accessor.ExpressionBody == null
                    && accessor.SemicolonToken.IsKind(SyntaxKind.SemicolonToken))
                && HasOnlyAbstractPublicModifiers(property.Modifiers);

        internal static bool IsRepresentableInterfaceIndexer(
            IndexerDeclarationSyntax indexer)
            => indexer.ExpressionBody == null
                && indexer.ExplicitInterfaceSpecifier == null
                && indexer.AccessorList != null
                && indexer.AccessorList.Accessors.All(accessor =>
                    accessor.Body == null
                    && accessor.ExpressionBody == null
                    && accessor.SemicolonToken.IsKind(SyntaxKind.SemicolonToken))
                && HasOnlyAbstractPublicModifiers(indexer.Modifiers);

        private static bool HasOnlyAbstractPublicModifiers(SyntaxTokenList modifiers)
            => modifiers.All(modifier =>
                modifier.IsKind(SyntaxKind.PublicKeyword)
                || modifier.IsKind(SyntaxKind.AbstractKeyword));

        /// <summary>
        /// Returns whether the interface declaration itself can be emitted exactly.
        /// The current emitter always writes a public, non-partial interface.
        /// </summary>
        public static bool IsRepresentableInterfaceDeclaration(
            InterfaceDeclarationSyntax node)
            => node.Modifiers.All(modifier => modifier.IsKind(SyntaxKind.PublicKeyword)
                || modifier.IsKind(SyntaxKind.InternalKeyword)
                || modifier.IsKind(SyntaxKind.PrivateKeyword)
                || modifier.IsKind(SyntaxKind.ProtectedKeyword));

        /// <summary>
        /// Returns whether the delegate surface can be represented exactly by the
        /// current native DelegateDefinitionNode.
        /// </summary>
        public static bool IsRepresentableDelegate(DelegateDeclarationSyntax node)
            => node.TypeParameterList == null
                && node.ConstraintClauses.Count == 0
                && node.AttributeLists.Count == 0
                && node.ReturnType is not RefTypeSyntax
                && node.Modifiers.Count == 1
                && node.Modifiers[0].IsKind(SyntaxKind.PublicKeyword);

        private static void Add(
            ICollection<SyntaxCapabilityDetection> detections,
            SyntaxNode node,
            string featureName)
            => detections.Add(CreateDetection(node, featureName));

        private static SyntaxCapabilityDetection CreateDetection(
            SyntaxNode node,
            string featureName)
        {
            var position = node.GetLocation().GetLineSpan().StartLinePosition;
            return new SyntaxCapabilityDetection(
                featureName,
                node.Kind().ToString(),
                position.Line + 1,
                position.Character + 1,
                node.SpanStart,
                node.Span.Length);
        }
    }

    /// <summary>
    /// Gets the support level for a feature.
    /// </summary>
    public static SupportLevel GetSupportLevel(string featureName)
    {
        return Features.TryGetValue(featureName, out var info) ? info.Support : SupportLevel.NotSupported;
    }

    /// <summary>
    /// Checks if a feature is fully supported.
    /// </summary>
    public static bool IsFullySupported(string featureName)
    {
        return GetSupportLevel(featureName) == SupportLevel.Full;
    }

    /// <summary>
    /// Checks if a feature is supported (full or partial).
    /// </summary>
    public static bool IsSupported(string featureName)
    {
        var level = GetSupportLevel(featureName);
        return level == SupportLevel.Full || level == SupportLevel.Partial;
    }

    /// <summary>
    /// Gets all features with a specific support level.
    /// </summary>
    public static IEnumerable<FeatureInfo> GetFeaturesBySupport(SupportLevel level)
    {
        return Features.Values.Where(f => f.Support == level);
    }

    /// <summary>
    /// Gets all registered features.
    /// </summary>
    public static IEnumerable<FeatureInfo> GetAllFeatures()
    {
        return Features.Values;
    }

    /// <summary>
    /// Gets the workaround text for an unsupported or partially supported feature.
    /// </summary>
    public static string? GetWorkaround(string featureName)
    {
        if (!Features.TryGetValue(featureName, out var info))
            return null;
        return GetWorkaroundText(info);
    }

    internal static string? GetWorkaroundText(FeatureInfo info) =>
        info.Workaround
            ?? (info.Support == SupportLevel.NotSupported
                ? "Run calor convert on the original C# and retain its converter-marked fallback; do not handwrite passthrough."
                : null);
}
