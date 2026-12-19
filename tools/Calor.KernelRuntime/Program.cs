using Calor.Compiler;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var result = Calor.Compiler.Program.Compile(File.ReadAllText(args[0]), Path.GetFileName(args[0]),
    new Calor.Compiler.CompilationOptions
    {
        ContractMode = ContractMode.Debug,
        VerifyContracts = false,
        VerifyRefinements = false,
        ElideProvenGuards = false
    });
if (result.HasErrors) return 2;
if (result.Ast is null) return 3;

var nodes = RecursiveAstWalker.DescendantsAndSelf(result.Ast).Distinct().ToArray();
var expected = nodes.OfType<EnsuresNode>().Select(x => x.Span.Start).ToHashSet();
var parameters = nodes.OfType<ParameterNode>().Count(p => p.InlineRefinement != null);
var root = CSharpSyntaxTree.ParseText(result.GeneratedCode).GetRoot();
if (root.ContainsDiagnostics) return 3;

var sites = new List<ObjectCreationExpressionSyntax>();
var found = new HashSet<int>();
var refinements = 0;
foreach (var statement in root.DescendantNodes().OfType<ThrowStatementSyntax>())
{
    if (statement.Parent is not IfStatementSyntax { Condition: PrefixUnaryExpressionSyntax condition } ||
        !condition.IsKind(SyntaxKind.LogicalNotExpression) ||
        statement.Expression is not ObjectCreationExpressionSyntax { ArgumentList: { } list } creation)
        continue;

    var arguments = list.Arguments;
    if (creation.Type.ToString() == "Calor.Runtime.ContractViolationException" &&
        arguments.Count == 9 && arguments[2].Expression.ToString() == "Calor.Runtime.ContractKind.Ensures" &&
        arguments[3].NameColon?.Name.Identifier.Text == "startOffset" &&
        arguments[3].Expression is LiteralExpressionSyntax { Token.Value: int offset })
    {
        // One written clause may guard several returns.
        found.Add(offset);
        sites.Add(creation);
    }
    else if (creation.Type.ToString() == "ArgumentOutOfRangeException" &&
        arguments.Count == 2 && arguments[0].Expression is InvocationExpressionSyntax name &&
        name.Expression.ToString() == "nameof" && name.ArgumentList.Arguments.Count == 1 &&
        arguments[1].Expression is LiteralExpressionSyntax message &&
        message.Token.ValueText == $"Violation of inline refinement for parameter '{name.ArgumentList.Arguments[0]}'")
    {
        refinements++;
        sites.Add(creation);
    }
}
if (!expected.SetEquals(found) || refinements != parameters || sites.Count == 0) return 3;

// Record only after exception construction succeeds, before any caller can catch it.
var observed = root.ReplaceNodes(sites, (_, expression) =>
    SyntaxFactory.InvocationExpression(SyntaxFactory.ParseExpression("global::KernelProbe.Record"))
        .WithArgumentList(SyntaxFactory.ArgumentList(
            SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(expression.WithoutTrivia()))))
        .WithTriviaFrom(expression));
File.WriteAllText(args[1], observed.ToFullString());
File.WriteAllText(args[2], """
    internal static class KernelProbe
    {
        private static readonly string Marker = Environment.GetEnvironmentVariable("KERNEL_MARKER")
            ?? throw new InvalidOperationException("Missing observation path");
        private static int _recorded;

        [System.Runtime.CompilerServices.ModuleInitializer]
        internal static void Loaded() => Write("L");

        internal static T Record<T>(T exception) where T : Exception
        {
            if (Interlocked.Exchange(ref _recorded, 1) == 0)
                Write("G");
            return exception;
        }

        private static void Write(string signal)
        {
            try
            {
                File.AppendAllText(Marker, signal);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Environment.FailFast("Guard observation failed", error);
            }
        }
    }
    """);
return 0;
