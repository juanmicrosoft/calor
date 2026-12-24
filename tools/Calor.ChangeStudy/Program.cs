// Syntax-only analysis for the 0.36 change-verification study
// (docs/plans/0.36-change-verification-registration.md, sections 3 and 4).
// It parses and compiles source text. It never builds, restores or runs third-party code.
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Calor.ChangeStudy;

public static class Program
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static int Main(string[] args)
    {
        if (args.Length == 0)
            return Usage();
        try
        {
            switch (args[0])
            {
                case "classify":
                    Print(Analysis.Classify(File.ReadAllText(args[1]), Enums(args)));
                    return 0;
                case "diff-batch":
                    // Each input line: <id>\t<old file or "-">\t<new file or "-">
                    foreach (var line in File.ReadLines(args[1]))
                    {
                        var parts = line.Split('\t');
                        var older = parts[1] == "-" ? null : File.ReadAllText(parts[1]);
                        var newer = parts[2] == "-" ? null : File.ReadAllText(parts[2]);
                        Print(new { id = parts[0], result = Analysis.Diff(older, newer, Enums(args)) });
                    }
                    return 0;
                case "compile":
                    Print(Isolation.Compile(File.ReadAllText(args[1]), Option(args, "--type")!,
                        Options(args, "--support").Select(File.ReadAllText).ToList()));
                    return 0;
                case "scope":
                    Print(Scope.Check(File.ReadAllText(args[1]), Option(args, "--type")!, Option(args, "--method")!, Enums(args)));
                    return 0;
                default:
                    return Usage();
            }
        }
        catch (IndexOutOfRangeException)
        {
            return Usage();
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("""
            usage:
              classify <file.cs> [--enums a,b]
              diff-batch <pairs.tsv> [--enums a,b]
              compile <file.cs> --type <Name> [--support <file.cs>]...
              scope <file.cs> --type <Name> --method <signature> [--enums a,b]
            """);
        return 2;
    }

    private static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Json));

    private static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static IEnumerable<string> Options(string[] args, string name)
    {
        for (var i = 0; i + 1 < args.Length; i++)
            if (args[i] == name)
                yield return args[i + 1];
    }

    private static HashSet<string> Enums(string[] args) =>
        (Option(args, "--enums") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
}

public sealed record MethodInfo(string Signature, bool Public, string Kind, string[] UnknownTypes);

public sealed record TypeInfo(string Name, string Kind, bool Strict, bool Relaxed, bool NonIntegerOnly, bool DecimalOnly,
    int PublicMethods, string[] Qualifying, string[] Possible, string[] UnknownTypes);

public sealed record TypeDiff(string Name, string Before, string After, string[] Changed, string[] ChangedAny);

public static class Analysis
{
    private enum TypeClass { Int, Bool, Enum, Decimal, NonInteger, Unknown, Other }

    public static SyntaxTree Parse(string text) =>
        CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview));

    public static IEnumerable<TypeDeclarationSyntax> Types(SyntaxTree tree) =>
        tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>();

    /// <summary>Registration 3.3: a component is a top-level, non-partial class.</summary>
    public static bool ComponentShape(TypeDeclarationSyntax t) =>
        t is ClassDeclarationSyntax
        && !t.Modifiers.Any(SyntaxKind.PartialKeyword)
        && t.TypeParameterList == null
        && !t.Ancestors().OfType<TypeDeclarationSyntax>().Any();

    private static TypeClass ClassOf(TypeSyntax? type, HashSet<string> enums, out string? unknown)
    {
        unknown = null;
        switch (type)
        {
            case PredefinedTypeSyntax p:
                return p.Keyword.Kind() switch
                {
                    SyntaxKind.IntKeyword => TypeClass.Int,
                    SyntaxKind.BoolKeyword => TypeClass.Bool,
                    SyntaxKind.DecimalKeyword => TypeClass.Decimal,
                    SyntaxKind.DoubleKeyword or SyntaxKind.FloatKeyword => TypeClass.NonInteger,
                    _ => TypeClass.Other,
                };
            case IdentifierNameSyntax or QualifiedNameSyntax or AliasQualifiedNameSyntax:
                var name = type switch
                {
                    IdentifierNameSyntax i => i.Identifier.ValueText,
                    QualifiedNameSyntax q => q.Right.Identifier.ValueText,
                    AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
                    _ => "",
                };
                if (type is QualifiedNameSyntax { Right: GenericNameSyntax } or AliasQualifiedNameSyntax { Name: GenericNameSyntax })
                    return TypeClass.Other;
                switch (name)
                {
                    case "Int32": return TypeClass.Int;
                    case "Boolean": return TypeClass.Bool;
                    case "Decimal": return TypeClass.Decimal;
                    case "Double" or "Single": return TypeClass.NonInteger;
                }
                if (enums.Contains(name))
                    return TypeClass.Enum;
                unknown = name;
                return TypeClass.Unknown;
            default:
                return TypeClass.Other;
        }
    }

    /// <summary>Registration 3.4: name, return type, parameter types and parameter names.</summary>
    public static string Identity(MethodDeclarationSyntax m) =>
        m.ReturnType.ToString().Replace(" ", "") + " " + m.Identifier.ValueText + "("
        + string.Join(",", m.ParameterList.Parameters.Select(p => (p.Type?.ToString().Replace(" ", "") ?? "?") + " " + p.Identifier.ValueText)) + ")";

    public static string Signature(MethodDeclarationSyntax m) =>
        m.Identifier.ValueText + "(" + string.Join(",", m.ParameterList.Parameters.Select(p => p.Type?.ToString().Replace(" ", "") ?? "?")) + ")";

    /// <summary>
    /// Kind is "qualifying" (registration 3.3), "possible" (qualifying if every unknown type name
    /// is an enum), "noninteger" (qualifying if decimal, double and float counted as integers),
    /// or "other".
    /// </summary>
    public static MethodInfo Describe(MethodDeclarationSyntax m, HashSet<string> enums)
    {
        var isPublic = m.Modifiers.Any(SyntaxKind.PublicKeyword);
        var unknown = new List<string>();
        var kind = "qualifying";
        void Fold(TypeSyntax? t)
        {
            switch (ClassOf(t, enums, out var name))
            {
                case TypeClass.Int or TypeClass.Bool or TypeClass.Enum:
                    break;
                case TypeClass.Unknown:
                    unknown.Add(name!);
                    if (kind == "qualifying") kind = "possible";
                    break;
                case TypeClass.Decimal:
                    if (kind is "qualifying" or "possible") kind = "decimal";
                    break;
                case TypeClass.NonInteger:
                    if (kind != "other") kind = "noninteger";
                    break;
                default:
                    kind = "other";
                    break;
            }
        }

        var hasBody = m.Body != null || m.ExpressionBody != null;
        if (!hasBody
            || m.TypeParameterList != null
            || m.Modifiers.Any(x => x.Kind() is SyntaxKind.AbstractKeyword or SyntaxKind.ExternKeyword or SyntaxKind.AsyncKeyword)
            || m.ParameterList.Parameters.Any(p => p.Modifiers.Count > 0 || p.Type == null))
        {
            kind = "other";
        }
        else
        {
            Fold(m.ReturnType);
            foreach (var p in m.ParameterList.Parameters)
                Fold(p.Type);
        }

        return new MethodInfo(Signature(m), isPublic, kind, unknown.Distinct().Order(StringComparer.Ordinal).ToArray());
    }

    public static TypeInfo Describe(TypeDeclarationSyntax t, HashSet<string> enums)
    {
        var methods = t.Members.OfType<MethodDeclarationSyntax>().Select(m => Describe(m, enums)).ToList();
        var publics = methods.Where(m => m.Public).ToList();
        var qualifying = methods.Where(m => m.Kind == "qualifying").Select(m => m.Signature).ToArray();
        var strict = ComponentShape(t) && publics.Count > 0 && publics.All(m => m.Kind == "qualifying");
        var nonIntegerOnly = !strict && publics.Count > 0
            && publics.All(m => m.Kind is "qualifying" or "noninteger" or "decimal")
            && publics.Any(m => m.Kind is "noninteger" or "decimal");
        var decimalOnly = nonIntegerOnly && publics.All(m => m.Kind is "qualifying" or "decimal");
        return new TypeInfo(
            t.Identifier.ValueText,
            t.Keyword.ValueText,
            strict,
            !strict && qualifying.Length > 0,
            nonIntegerOnly,
            decimalOnly,
            publics.Count,
            qualifying,
            methods.Where(m => m.Kind == "possible").Select(m => m.Signature).ToArray(),
            methods.Where(m => m.Kind == "possible").SelectMany(m => m.UnknownTypes).Distinct().Order(StringComparer.Ordinal).ToArray());
    }

    public static TypeInfo[] Classify(string text, HashSet<string> enums) =>
        Types(Parse(text)).Select(t => Describe(t, enums)).ToArray();

    private static string Status(TypeInfo? t) => t == null ? "absent" : t.Strict ? "strict" : t.Relaxed ? "relaxed" : "neither";

    private static SyntaxNode? Body(MethodDeclarationSyntax m) => (SyntaxNode?)m.Body ?? m.ExpressionBody;

    /// <summary>
    /// For each type present in either revision: its status before and after, and the qualifying
    /// methods present in both (same name and parameter types) whose bodies are not equivalent
    /// syntax trees, ignoring trivia (registration 3.4).
    /// </summary>
    public static TypeDiff[] Diff(string? older, string? newer, HashSet<string> enums)
    {
        var before = older == null ? [] : Types(Parse(older)).Where(t => !t.Ancestors().OfType<TypeDeclarationSyntax>().Any()).GroupBy(t => t.Identifier.ValueText).ToDictionary(g => g.Key, g => g.First());
        var after = newer == null ? [] : Types(Parse(newer)).Where(t => !t.Ancestors().OfType<TypeDeclarationSyntax>().Any()).GroupBy(t => t.Identifier.ValueText).ToDictionary(g => g.Key, g => g.First());
        var result = new List<TypeDiff>();
        foreach (var name in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            before.TryGetValue(name, out var b);
            after.TryGetValue(name, out var a);
            var changed = new List<string>();
            var changedAny = new List<string>();
            if (a != null && b != null)
            {
                var old = b.Members.OfType<MethodDeclarationSyntax>()
                    .GroupBy(Identity).ToDictionary(g => g.Key, g => g.First());
                foreach (var m in a.Members.OfType<MethodDeclarationSyntax>())
                {
                    if (!old.TryGetValue(Identity(m), out var prior))
                        continue;
                    var (x, y) = (Body(prior), Body(m));
                    if (x == null && y == null)
                        continue;
                    if (x == null || y == null || !SyntaxFactory.AreEquivalent(x, y, topLevel: false))
                    {
                        changedAny.Add(Signature(m));
                        if (Describe(m, enums).Kind == "qualifying" && Describe(prior, enums).Kind == "qualifying")
                            changed.Add(Signature(m));
                    }
                }
            }

            result.Add(new TypeDiff(name,
                Status(b == null ? null : Describe(b, enums)),
                Status(a == null ? null : Describe(a, enums)),
                changed.Distinct().ToArray(),
                changedAny.Distinct().ToArray()));
        }

        return result.ToArray();
    }
}

public sealed record CompileResult(bool Ok, string[] Errors, string[] Missing, string[] DroppedUsings, string[] SupportUsed);

public static class Isolation
{
    private const string ImplicitUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;

        """;

    private static readonly Lazy<MetadataReference[]> Bcl = new(() =>
    {
        // The shared framework directory only: the base class library, nothing app-local.
        var dir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return Directory.GetFiles(dir, "*.dll")
            .Where(f => Path.GetFileName(f) is var n && (n.StartsWith("System.", StringComparison.Ordinal) || n is "mscorlib.dll" or "netstandard.dll"))
            .Select(f => (MetadataReference)MetadataReference.CreateFromFile(f))
            .ToArray();
    });

    private static string Wrap(SyntaxNode declaration)
    {
        var text = declaration.ToFullString();
        foreach (var ns in declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
            text = $"namespace {ns.Name} {{\n{text}\n}}";
        foreach (var outer in declaration.Ancestors().OfType<TypeDeclarationSyntax>())
            return ""; // nested declarations are not lifted
        return text;
    }

    /// <summary>
    /// Compiles one type alone against the base class library, with the enum and constants-only
    /// declarations it names taken from the support files (registration 3.5). A using directive
    /// that does not resolve is dropped. Nothing is executed.
    /// </summary>
    public static CompileResult Compile(string file, string typeName, IReadOnlyList<string> support)
    {
        var tree = Analysis.Parse(file);
        var type = Analysis.Types(tree).FirstOrDefault(t => t.Identifier.ValueText == typeName);
        if (type == null)
            return new CompileResult(false, ["type not found"], [], [], []);
        if (type.Ancestors().OfType<TypeDeclarationSyntax>().Any())
            return new CompileResult(false, ["nested type"], [], [], []);

        var usings = tree.GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>()
            .Where(u => u.Ancestors().All(a => a is CompilationUnitSyntax || a.Contains(type)))
            .Select(u => u.WithoutTrivia().ToFullString()).Distinct().ToList();

        // Enum and constants-only declarations available from the support files, by simple name.
        var available = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var text in support.Prepend(file))
        {
            var root = Analysis.Parse(text).GetRoot();
            foreach (var d in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
                if (d != type && Wrap(d) is { Length: > 0 } w) available.TryAdd(d.Identifier.ValueText, w);
        }

        var dropped = new List<string>();
        var used = new List<string>();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: false,
            nullableContextOptions: NullableContextOptions.Enable);
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        for (var round = 0; round < 30; round++)
        {
            var main = string.Join("\n", usings) + "\n" + Wrap(type);
            var trees = new List<SyntaxTree>
            {
                CSharpSyntaxTree.ParseText(ImplicitUsings, parse, "implicit.cs"),
                CSharpSyntaxTree.ParseText(main, parse, "component.cs"),
            };
            trees.AddRange(used.Select((n, i) => CSharpSyntaxTree.ParseText(available[n], parse, $"support{i}.cs")));
            var errors = CSharpCompilation.Create("scratch", trees, Bcl.Value, options).GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (errors.Count == 0)
                return new CompileResult(true, [], [], dropped.ToArray(), used.ToArray());

            var progressed = false;
            var missing = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var d in errors)
            {
                var node = d.Location.SourceTree?.GetRoot().FindNode(d.Location.SourceSpan);
                var directive = node?.AncestorsAndSelf().OfType<UsingDirectiveSyntax>().FirstOrDefault();
                if (directive != null && d.Location.SourceTree!.FilePath == "component.cs")
                {
                    var text = directive.WithoutTrivia().ToFullString();
                    if (usings.Remove(text))
                    {
                        dropped.Add(text);
                        progressed = true;
                    }

                    continue;
                }

                if (d.Id is "CS0246" or "CS0103" && node != null)
                {
                    var name = node.ToString().Split('.')[0].Split('<')[0];
                    if (available.ContainsKey(name) && !used.Contains(name) && used.Count < 20)
                    {
                        used.Add(name);
                        progressed = true;
                    }
                    else
                    {
                        missing.Add(name);
                    }
                }
            }

            if (!progressed)
            {
                return new CompileResult(false,
                    errors.Take(5).Select(d => $"{d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}").ToArray(),
                    missing.ToArray(), dropped.ToArray(), used.ToArray());
            }
        }

        return new CompileResult(false, ["did not settle in 30 rounds"], [], dropped.ToArray(), used.ToArray());
    }
}

public sealed record ScopeResult(bool Found, bool Supported, string[] Reasons);

public static class Scope
{
    /// <summary>
    /// Criterion 4 of the screen (registration section 4): is the method built only from the
    /// registered statement and expression forms? Reasons are grouped as call, loop, field, type
    /// or other.
    /// </summary>
    public static ScopeResult Check(string file, string typeName, string signature, HashSet<string> enums)
    {
        var type = Analysis.Types(Analysis.Parse(file)).FirstOrDefault(t => t.Identifier.ValueText == typeName);
        var method = type?.Members.OfType<MethodDeclarationSyntax>().FirstOrDefault(m => Analysis.Signature(m) == signature);
        if (type == null || method == null)
            return new ScopeResult(false, false, ["not found"]);
        if (Analysis.Describe(method, enums).Kind != "qualifying")
            return new ScopeResult(true, false, ["type"]);

        var reasons = new SortedSet<string>(StringComparer.Ordinal);
        var locals = new HashSet<string>(method.ParameterList.Parameters.Select(p => p.Identifier.ValueText), StringComparer.Ordinal);
        var body = (SyntaxNode?)method.Body ?? method.ExpressionBody!;
        foreach (var d in body.DescendantNodes().OfType<VariableDeclaratorSyntax>())
            locals.Add(d.Identifier.ValueText);

        foreach (var node in body.DescendantNodesAndSelf())
        {
            // A throw's operand is opaque: `throw new X(...)` is allowed where a throw is allowed.
            if (node.Ancestors().Any(a => a is ThrowStatementSyntax or ThrowExpressionSyntax))
                continue;
            switch (node)
            {
                case ForStatementSyntax or ForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax:
                    reasons.Add("loop");
                    break;
                case InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax
                    or AwaitExpressionSyntax or ElementAccessExpressionSyntax:
                    reasons.Add("call");
                    break;
                case MemberAccessExpressionSyntax access:
                    // An enum member (Enum.Member) is a literal; anything else is a field or property.
                    if (!(access.Expression is IdentifierNameSyntax owner && enums.Contains(owner.Identifier.ValueText)))
                        reasons.Add("field");
                    break;
                case IdentifierNameSyntax id when id.Parent is not MemberAccessExpressionSyntax
                    && id.Parent is not VariableDeclarationSyntax
                    && id.Parent is not ConstantPatternSyntax
                    && !locals.Contains(id.Identifier.ValueText)
                    && !enums.Contains(id.Identifier.ValueText)
                    && id.Identifier.ValueText != "var":
                    reasons.Add("field");
                    break;
                case ThisExpressionSyntax or BaseExpressionSyntax:
                    reasons.Add("field");
                    break;
                case PredefinedTypeSyntax p when p.Keyword.Kind() is not (SyntaxKind.IntKeyword or SyntaxKind.BoolKeyword):
                    reasons.Add("type");
                    break;
                case LiteralExpressionSyntax lit when lit.Kind() is not (SyntaxKind.NumericLiteralExpression
                    or SyntaxKind.TrueLiteralExpression or SyntaxKind.FalseLiteralExpression):
                    reasons.Add("type");
                    break;
                case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.NumericLiteralExpression) && lit.Token.Value is not int:
                    reasons.Add("type");
                    break;
                case ThrowStatementSyntax t when !(t.Parent is BlockSyntax block
                        && (block.Parent is IfStatementSyntax or ElseClauseSyntax && block.Statements.Count == 1
                            || block == method.Body && block.Statements[^1] == t)
                    || t.Parent is IfStatementSyntax or ElseClauseSyntax):
                    reasons.Add("other");
                    break;
                case CheckedStatementSyntax or CheckedExpressionSyntax or TryStatementSyntax or CastExpressionSyntax
                    or GotoStatementSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax
                    or UsingStatementSyntax or LockStatementSyntax or YieldStatementSyntax or ThrowExpressionSyntax
                    or IsPatternExpressionSyntax or InterpolatedStringExpressionSyntax or TupleExpressionSyntax
                    or DefaultExpressionSyntax or SizeOfExpressionSyntax or TypeOfExpressionSyntax:
                    reasons.Add("other");
                    break;
                case BinaryExpressionSyntax b when b.Kind() is SyntaxKind.BitwiseAndExpression or SyntaxKind.BitwiseOrExpression
                    or SyntaxKind.ExclusiveOrExpression or SyntaxKind.LeftShiftExpression or SyntaxKind.RightShiftExpression
                    or SyntaxKind.UnsignedRightShiftExpression or SyntaxKind.CoalesceExpression or SyntaxKind.IsExpression
                    or SyntaxKind.AsExpression:
                    reasons.Add("other");
                    break;
                case PrefixUnaryExpressionSyntax u when u.Kind() is SyntaxKind.BitwiseNotExpression:
                    reasons.Add("other");
                    break;
                case PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax when
                    node.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                        or SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression
                    && node.Parent is not (ExpressionStatementSyntax or ForStatementSyntax):
                    reasons.Add("other");
                    break;
                case AssignmentExpressionSyntax assign when assign.Parent is not ExpressionStatementSyntax
                    || assign.Kind() is not (SyntaxKind.SimpleAssignmentExpression or SyntaxKind.AddAssignmentExpression
                        or SyntaxKind.SubtractAssignmentExpression or SyntaxKind.MultiplyAssignmentExpression
                        or SyntaxKind.DivideAssignmentExpression or SyntaxKind.ModuloAssignmentExpression):
                    reasons.Add("other");
                    break;
                case SwitchSectionSyntax section when section.Labels.Any(l => l is CasePatternSwitchLabelSyntax)
                    || section.Statements.LastOrDefault() is not (BreakStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax):
                    reasons.Add("other");
                    break;
                case SwitchExpressionArmSyntax arm when arm.Pattern is not (ConstantPatternSyntax or DiscardPatternSyntax) || arm.WhenClause != null:
                    reasons.Add("other");
                    break;
                case ReturnStatementSyntax { Expression: null }:
                    reasons.Add("other");
                    break;
            }
        }

        return new ScopeResult(true, reasons.Count == 0, reasons.ToArray());
    }
}
