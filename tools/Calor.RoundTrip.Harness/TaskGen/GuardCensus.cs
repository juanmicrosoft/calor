using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Calor.RoundTrip.Harness.TaskGen;

internal static class GuardCensus
{
    internal sealed record Site(string Path, int Line, int Column, string Member, string Shape,
        string Exception, bool CustomMessage, string Container, string Dispatch, bool Leading, bool Dominating,
        bool NullGuard, string[] ParamTypes, bool ParamWritten, string FileStatus, string? Helper,
        bool Liftable, bool LiftableWide);

    private sealed record Guard(SyntaxNode Node, string Shape, string Exception, IParameterSymbol[] Tested,
        bool Pure, bool Simple, bool NullGuard, string? Name, bool Message, bool ActualValue, string? Helper = null,
        int? ForwardedName = null);

    private sealed record Body(string Path, SemanticModel Model, IMethodSymbol Method, SyntaxNode Root)
    {
        public IEnumerable<SyntaxNode> Statements => Root is BlockSyntax block ? block.Statements : [Root];
        public List<Guard> Guards { get; } = [];
        public List<IInvocationOperation> Calls { get; } = [];
        public bool WholeGuard(SyntaxNode statement) => Guards.Any(g =>
            (g.Node == statement && statement is not IfStatementSyntax { Else: not null })
            || statement is ExpressionStatementSyntax expression && g.Node == expression.Expression);
    }

    internal static Site[] Scan(CSharpCompilation compilation, Dictionary<string, SyntaxTree> trees,
        IReadOnlyDictionary<string, string> classes)
    {
        var error = compilation.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        if (error != null)
            throw new InvalidDataException($"Cannot resolve guard census input: {error}");
        var bodies = new List<Body>();
        foreach (var (path, tree) in trees.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                SyntaxNode? root = node switch
                {
                    BaseMethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody?.Expression,
                    AccessorDeclarationSyntax a => (SyntaxNode?)a.Body ?? a.ExpressionBody?.Expression,
                    LocalFunctionStatementSyntax l => (SyntaxNode?)l.Body ?? l.ExpressionBody?.Expression,
                    AnonymousFunctionExpressionSyntax f => f.Body,
                    IndexerDeclarationSyntax i => i.ExpressionBody?.Expression,
                    _ => null
                };
                if (root == null) continue;
                var method = node switch
                {
                    AnonymousFunctionExpressionSyntax => (model.GetOperation(node) as IAnonymousFunctionOperation)?.Symbol,
                    IndexerDeclarationSyntax i => model.GetDeclaredSymbol(i)?.GetMethod,
                    _ => model.GetDeclaredSymbol(node) as IMethodSymbol
                };
                if (method is not { Parameters.Length: > 0 }) continue;
                var body = new Body(path, model, method, root);
                FindGuards(body);
                bodies.Add(body);
            }
        }

        // A wrapper may precede its callee, and guard-only helpers can call other helpers.
        var helpers = new Dictionary<IMethodSymbol, Body>(SymbolEqualityComparer.Default);
        while (true)
        {
            var added = false;
            foreach (var body in bodies)
                if (body.Guards.Count > 0 && body.Statements.All(body.WholeGuard))
                    added |= helpers.TryAdd(body.Method.OriginalDefinition, body);
            if (!added) break;
            foreach (var body in bodies)
                foreach (var call in body.Calls.ToArray())
                    if (helpers.TryGetValue(call.TargetMethod.OriginalDefinition, out var target))
                    {
                        body.Calls.Remove(call);
                        ProjectCall(body, call, target);
                    }
        }
        return bodies.SelectMany(b => Records(b, classes[b.Path]))
            .OrderBy(g => g.Path, StringComparer.Ordinal).ThenBy(g => g.Line).ThenBy(g => g.Column).ToArray();
    }

    private static void FindGuards(Body body)
    {
        var model = body.Model;
        foreach (var node in body.Root.DescendantNodesAndSelf(n =>
                     n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
        {
            if (node is InvocationExpressionSyntax invocation && model.GetOperation(invocation) is IInvocationOperation call)
            {
                var method = call.TargetMethod;
                if (method.IsStatic && method.Name.StartsWith("ThrowIf", StringComparison.Ordinal)
                    && method.ContainingNamespace.ToDisplayString() == "System"
                    && method.ContainingType.Locations.All(l => l.IsInMetadata) && IsException(method.ContainingType))
                {
                    var args = call.Arguments.Where(a => a.Parameter?.Name != "paramName" &&
                        (method.ContainingType.ToDisplayString() != "System.ObjectDisposedException" || a.Parameter?.Ordinal == 0))
                        .Select(a => a.Value).ToArray();
                    var tested = Parameters(body, args);
                    if (tested.Length == 0) continue;
                    body.Guards.Add(new Guard(node, "throw-helper", method.ContainingType.ToDisplayString(), tested,
                        args.All(Pure), args.All(a => Simple(a, body.Method)), method.Name.StartsWith("ThrowIfNull", StringComparison.Ordinal),
                        Argument(call.Arguments, "paramName"), false, false,
                        ForwardedName: NameParameter(body, call.Arguments)));
                }
                else if (method.Locations.Any(l => l.IsInSource))
                    body.Calls.Add(call);
                continue;
            }
            ExpressionSyntax condition;
            ExpressionSyntax exception;
            if (node is IfStatementSyntax test && Unblock(test.Statement) is ThrowStatementSyntax { Expression: { } thrown })
                (condition, exception) = (test.Condition, thrown);
            else if (node is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.CoalesceExpression)
                     && binary.Right is ThrowExpressionSyntax coalesce)
                (condition, exception) = (binary.Left, coalesce.Expression);
            else continue;

            var op = model.GetOperation(Unwrap(condition)) ?? throw new InvalidDataException($"Unbound condition: {condition}");
            var parameters = Parameters(body, [op]);
            if (parameters.Length == 0) continue;
            var value = model.GetOperation(Unwrap(exception));
            var type = value?.Type ?? model.GetTypeInfo(exception).ConvertedType
                ?? throw new InvalidDataException($"Unresolved exception: {exception}");
            var arguments = (value as IObjectCreationOperation)?.Arguments ?? [];
            var message = arguments.FirstOrDefault(a => a.Parameter?.Name == "message" && !a.IsImplicit);
            var custom = message != null && !(message.Value.ConstantValue is { HasValue: true, Value: null }
                || parameters.Any(p => p.Name == Argument(arguments, "message")));
            var isIf = node is IfStatementSyntax;
            body.Guards.Add(new Guard(node, isIf ? "if-throw" : "coalesce-throw", type.ToDisplayString(),
                parameters, Pure(op), Simple(op, body.Method), !isIf || NullTest(op), Argument(arguments, "paramName"),
                custom, arguments.Any(a => a.Parameter?.Name == "actualValue" && !a.IsImplicit),
                ForwardedName: NameParameter(body, arguments)));
        }
    }

    private static StatementSyntax Unblock(StatementSyntax statement) =>
        statement is BlockSyntax { Statements: [var only] } ? Unblock(only) : statement;

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression) =>
        expression is ParenthesizedExpressionSyntax parens ? Unwrap(parens.Expression) : expression;

    private static bool IsException(INamedTypeSymbol? type)
    {
        for (; type != null; type = type.BaseType)
            if (type.ToDisplayString() == "System.Exception") return true;
        return false;
    }

    private static string? Argument(IEnumerable<IArgumentOperation> args, string name) =>
        args.FirstOrDefault(a => a.Parameter?.Name == name)?.Value.ConstantValue is
            { HasValue: true, Value: string text } ? text : null;

    private static int? NameParameter(Body body, IEnumerable<IArgumentOperation> args, string name = "paramName") =>
        args.FirstOrDefault(a => a.Parameter?.Name == name)?.Value is IParameterReferenceOperation reference
        && SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, body.Method)
            ? reference.Parameter.Ordinal : null;

    private static IParameterSymbol[] Parameters(Body body, IOperation[] expressions) =>
        body.Method.Parameters.Where(p => expressions.Any(e => Reads(e, p))).ToArray();

    private static bool Reads(IOperation op, IParameterSymbol parameter) => op switch
    {
        INameOfOperation or IAnonymousFunctionOperation or IArgumentOperation { Parameter.RefKind: RefKind.Out } => false,
        ISimpleAssignmentOperation assignment => Reads(assignment.Value, parameter),
        IParameterReferenceOperation reference => SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter),
        _ => op.ChildOperations.Any(child => Reads(child, parameter))
    };

    private static bool Simple(IOperation op, IMethodSymbol? owner) => op.ConstantValue.HasValue || op switch
    {
        IParameterReferenceOperation p => owner == null || SymbolEqualityComparer.Default.Equals(p.Parameter.ContainingSymbol, owner),
        IBinaryOperation { OperatorMethod: null } or IUnaryOperation { OperatorMethod: null }
            or IConversionOperation { OperatorMethod: null } or IParenthesizedOperation or IIsPatternOperation
            or IConstantPatternOperation or IRelationalPatternOperation or IBinaryPatternOperation
            or INegatedPatternOperation or IConditionalOperation or IIsTypeOperation => op.ChildOperations.All(child => Simple(child, owner)),
        _ => false
    };

    private static bool Pure(IOperation op) => Simple(op, owner: null) || op switch
    {
        IInvocationOperation { TargetMethod.Name: "ReferenceEquals", TargetMethod.ContainingType.SpecialType: SpecialType.System_Object }
            or IInvocationOperation { TargetMethod.Name: "IsNullOrEmpty" or "IsNullOrWhiteSpace",
                TargetMethod.ContainingType.SpecialType: SpecialType.System_String } => op.ChildOperations.All(Pure),
        IArgumentOperation or ILocalReferenceOperation or IInstanceReferenceOperation or IFieldReferenceOperation or IArrayElementReferenceOperation
            or IBinaryOperation { OperatorMethod: null } or IUnaryOperation { OperatorMethod: null }
            or IConversionOperation { OperatorMethod: null } or IConditionalOperation
            or IPropertyReferenceOperation { Property.Name: "Length", Instance.Type: IArrayTypeSymbol or { SpecialType: SpecialType.System_String } }
            => op.ChildOperations.All(Pure),
        _ => false
    };

    private static bool NullTest(IOperation op) => op.DescendantsAndSelf().Any(n => n switch
    {
        IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } b =>
            b.LeftOperand.ConstantValue is { HasValue: true, Value: null } ||
            b.RightOperand.ConstantValue is { HasValue: true, Value: null },
        IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } } => true,
        IInvocationOperation { TargetMethod.Name: "IsNullOrEmpty" or "IsNullOrWhiteSpace",
            TargetMethod.ContainingType.SpecialType: SpecialType.System_String } => true,
        IInvocationOperation { TargetMethod.Name: "ReferenceEquals", TargetMethod.ContainingType.SpecialType: SpecialType.System_Object } call =>
            call.Arguments.Any(a => a.Value.ConstantValue is { HasValue: true, Value: null }),
        _ => false
    });

    private static void ProjectCall(Body body, IInvocationOperation call, Body target)
    {
        // Keep checks separate through every wrapper: a later caller can pass a constant
        // for one formal and a parameter for another. Collapse only at the reporting boundary.
        var pure = call.Arguments.All(a => Pure(a.Value)) && (call.Instance == null || Pure(call.Instance));
        foreach (var guard in target.Guards)
        {
            var args = call.Arguments.Where(a => guard.Tested.Any(p => p.Ordinal == a.Parameter?.Ordinal))
                .Select(a => a.Value).ToArray();
            var tested = Parameters(body, args);
            if (tested.Length == 0) continue;
            var name = guard.ForwardedName is int index ? call.TargetMethod.Parameters[index].Name : null;
            body.Guards.Add(guard with
            {
                Node = call.Syntax, Shape = "project-helper", Helper = target.Method.ToDisplayString(), Tested = tested,
                Pure = guard.Pure && pure, Simple = guard.Simple && args.All(a => Simple(a, body.Method)),
                Name = name == null ? guard.Name : Argument(call.Arguments, name),
                ForwardedName = name == null ? null : NameParameter(body, call.Arguments, name)
            });
        }
    }

    private static Guard AtSite(Body body, IGrouping<SyntaxNode, Guard> checks)
    {
        var first = checks.First();
        if (checks.Count() == 1) return first;
        return first with
        {
            Exception = string.Join(", ", checks.Select(g => g.Exception).Distinct().Order(StringComparer.Ordinal)),
            Tested = body.Method.Parameters.Where(p => checks.Any(g => g.Tested.Contains(p, SymbolEqualityComparer.Default))).ToArray(),
            Pure = checks.All(g => g.Pure), Simple = checks.All(g => g.Simple), NullGuard = checks.Any(g => g.NullGuard),
            Name = checks.All(g => g.Name == first.Name) ? first.Name : null,
            Message = checks.Any(g => g.Message), ActualValue = checks.Any(g => g.ActualValue)
        };
    }

    private static IEnumerable<Site> Records(Body body, string status)
    {
        if (body.Guards.Count == 0) yield break;
        var method = body.Method;
        var dispatch = Dispatch(method);
        var container = method.MethodKind switch
        {
            MethodKind.Constructor => "constructor",
            MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove => "accessor",
            MethodKind.UserDefinedOperator or MethodKind.Conversion => "operator",
            MethodKind.LocalFunction => "local function",
            MethodKind.AnonymousFunction => "lambda",
            _ => "method"
        };
        var flow = body.Root is BlockSyntax block ? body.Model.AnalyzeDataFlow(block)
            : body.Model.AnalyzeDataFlow((ExpressionSyntax)body.Root);
        if (flow is not { Succeeded: true })
            throw new InvalidDataException($"Cannot analyze parameter writes: {method}");
        foreach (var checks in body.Guards.GroupBy(g => g.Node))
        {
            var g = AtSite(body, checks);
            var position = g.Node.GetLocation().GetLineSpan().StartLinePosition;
            var statement = body.Statements.Single(s => s.Span.Contains(g.Node.Span));
            var top = g.Node == statement || statement switch
            {
                ExpressionSyntax expression => Unwrap(expression) == g.Node,
                ExpressionStatementSyntax e => e.Expression == g.Node || e.Expression is AssignmentExpressionSyntax a && Unwrap(a.Right) == g.Node,
                ReturnStatementSyntax { Expression: { } value } => Unwrap(value) == g.Node,
                LocalDeclarationStatementSyntax { Declaration.Variables: [{ Initializer.Value: { } value }] } =>
                    Unwrap(value) == g.Node,
                _ => false
            };
            var leading = top && body.Statements.TakeWhile(s => s != statement).All(body.WholeGuard);
            var written = g.Tested.Any(p => flow.WrittenInside.Contains(p, SymbolEqualityComparer.Default));
            var wide = status == "native" && leading && g.Exception == "System.ArgumentOutOfRangeException"
                && g.Tested.Any(p => p.Name == g.Name) && g.Simple && !g.NullGuard && !written && !g.ActualValue;
            yield return new Site(body.Path, position.Line + 1, position.Character + 1, method.ToDisplayString(),
                g.Shape, g.Exception, g.Message, container, dispatch, leading, top && g.Pure, g.NullGuard,
                g.Tested.Select(p => p.Type.ToDisplayString()).ToArray(), written, status, g.Helper,
                wide && g.Shape == "if-throw" && dispatch is "static" or "instance" && !g.Message, wide);
        }
    }

    private static string Dispatch(IMethodSymbol method)
    {
        var member = method.AssociatedSymbol ?? method;
        if (method.ExplicitInterfaceImplementations.Length != 0 ||
            method.ContainingType.AllInterfaces.SelectMany(i => i.GetMembers(member.Name))
                .Any(m => SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(m), member)))
            return "interface implementation";
        if (method.IsVirtual || method.IsAbstract || method.IsOverride) return "virtual/abstract/override";
        return method.IsStatic ? "static" : "instance";
    }
}
