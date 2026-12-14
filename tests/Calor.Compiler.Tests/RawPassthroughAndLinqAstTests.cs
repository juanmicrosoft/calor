using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Migration;
using Calor.Compiler.Parsing;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// Tests for R2 (§RAW C# passthrough) and R6 (LINQ conversion produces valid AST nodes).
/// </summary>
public class RawPassthroughAndLinqAstTests
{
    #region R2: §RAW C# passthrough

    #endregion

    #region R6: LINQ conversion produces valid AST nodes

    [Fact]
    public void ConvertQueryExpression_Where_ProducesCallExpressionNode()
    {
        var csharp = """
            using System.Linq;
            public class Test
            {
                public void Run()
                {
                    var items = new[] { 1, 2, 3, 4, 5 };
                    var result = from x in items where x > 3 select x;
                }
            }
            """;

        var converter = new CSharpToCalorConverter(new ConversionOptions { Fidelity = ConversionFidelity.Lossy });
        var result = converter.Convert(csharp);

        // The conversion should succeed (no exceptions)
        Assert.NotNull(result.Ast);

        // The LINQ query should NOT produce a ReferenceNode with raw Calor text
        // (which was the old behavior). Instead it should produce proper AST nodes.
        var allNodes = CollectAllNodes(result.Ast);
        var referenceNodes = allNodes.OfType<ReferenceNode>().ToList();

        // No ReferenceNode should contain raw Calor syntax like "§C{" or "§/C"
        foreach (var refNode in referenceNodes)
        {
            Assert.DoesNotContain("§C{", refNode.Name);
            Assert.DoesNotContain("§/C", refNode.Name);
            Assert.DoesNotContain("§LAM", refNode.Name);
        }
    }

    [Fact]
    public void ConvertQueryExpression_WhereSelect_ProducesChainedCallNode()
    {
        var csharp = """
            using System.Linq;
            public class Test
            {
                public void Run()
                {
                    var items = new[] { 1, 2, 3, 4, 5 };
                    var result = from x in items where x > 3 select x * 2;
                }
            }
            """;

        var converter = new CSharpToCalorConverter(new ConversionOptions { Fidelity = ConversionFidelity.Lossy });
        var result = converter.Convert(csharp);

        Assert.NotNull(result.Ast);

        var binding = Assert.Single(CollectAllNodes(result.Ast).OfType<BindStatementNode>(), b => b.Name == "result");
        var select = Assert.IsType<ExpressionCallNode>(binding.Initializer);
        var member = Assert.IsType<FieldAccessNode>(select.TargetExpression);
        Assert.Equal("Select", member.FieldName);
        var where = Assert.IsType<CallExpressionNode>(member.Target);
        Assert.Equal("items.Where", where.Target);
        Assert.IsType<LambdaExpressionNode>(Assert.Single(where.Arguments));
        Assert.IsType<LambdaExpressionNode>(Assert.Single(select.Arguments));
        Assert.DoesNotContain("_chain", result.CalorSource);
    }

    [Fact]
    public void ConvertQueryExpression_Where_HasLambdaArgument()
    {
        var csharp = """
            using System.Linq;
            public class Test
            {
                public void Run()
                {
                    var items = new[] { 1, 2, 3 };
                    var result = from x in items where x > 1 select x;
                }
            }
            """;

        var converter = new CSharpToCalorConverter(new ConversionOptions { Fidelity = ConversionFidelity.Lossy });
        var result = converter.Convert(csharp);

        Assert.NotNull(result.Ast);

        var allNodes = CollectAllNodes(result.Ast);
        var callNodes = allNodes.OfType<CallExpressionNode>().ToList();
        var whereCall = callNodes.FirstOrDefault(c => c.Target.Contains("Where"));

        Assert.NotNull(whereCall);
        // The Where call should have a LambdaExpressionNode as an argument
        var lambdaArg = whereCall.Arguments.OfType<LambdaExpressionNode>().FirstOrDefault();
        Assert.NotNull(lambdaArg);
        Assert.NotEmpty(lambdaArg.Id);
        Assert.Single(lambdaArg.Parameters);
    }

    [Fact]
    public void ConvertQueryExpression_Join_FoldsSelectIntoResultSelector()
    {
        var csharp = """
            using System.Linq;
            public class Test
            {
                public void Run()
                {
                    var orders = new[] { 1, 2 };
                    var products = new[] { 2, 3 };
                    var result = from o in orders
                                 join p in products on o equals p
                                 select o + p;
                }
            }
            """;

        var converter = new CSharpToCalorConverter(new ConversionOptions { Fidelity = ConversionFidelity.Lossy });
        var result = converter.Convert(csharp);

        Assert.NotNull(result.Ast);

        var allNodes = CollectAllNodes(result.Ast);
        var callNodes = allNodes.OfType<CallExpressionNode>().ToList();

        // The select projection is folded into the Join's result selector (4th arg),
        // so the outermost call IS the Join — no separate Select call.
        var joinCall = callNodes.FirstOrDefault(c => c.Target.Contains("Join"));
        Assert.NotNull(joinCall);

        // Join should have 4 arguments: inner collection, outer key, inner key, result selector
        Assert.Equal(4, joinCall.Arguments.Count);

        // The result selector (4th arg) should be a 2-parameter lambda with the projection
        var resultLambda = joinCall.Arguments[3] as LambdaExpressionNode;
        Assert.NotNull(resultLambda);
        Assert.Equal(2, resultLambda.Parameters.Count);
    }

    #endregion

    #region Helpers

    private static ModuleNode ParseModule(string source)
    {
        var diagnostics = new DiagnosticBag();
        diagnostics.SetFilePath("test.calr");

        var lexer = new Lexer(source, diagnostics);
        var tokens = lexer.TokenizeAllForParser();

        var parser = new Parser(tokens, diagnostics);
        var module = parser.Parse();

        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Select(d => d.Message)));
        return module;
    }

    private static string ParseAndEmit(string source)
    {
        var diagnostics = new DiagnosticBag();
        diagnostics.SetFilePath("test.calr");

        var lexer = new Lexer(source, diagnostics);
        var tokens = lexer.TokenizeAllForParser();

        var parser = new Parser(tokens, diagnostics);
        var module = parser.Parse();

        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Select(d => d.Message)));

        var emitter = new CSharpEmitter();
        return emitter.Emit(module);
    }

    /// <summary>
    /// Recursively collects all AST nodes from a module for inspection.
    /// </summary>
    private static List<AstNode> CollectAllNodes(ModuleNode module)
    {
        var nodes = new List<AstNode>();
        CollectNodes(module, nodes);
        return nodes;
    }

    private static void CollectNodes(AstNode node, List<AstNode> results)
    {
        results.Add(node);

        switch (node)
        {
            case ModuleNode m:
                foreach (var f in m.Functions) CollectNodes(f, results);
                foreach (var c in m.Classes) CollectNodes(c, results);
                break;
            case FunctionNode f:
                foreach (var s in f.Body) CollectNodes(s, results);
                break;
            case ClassDefinitionNode c:
                foreach (var method in c.Methods) CollectNodes(method, results);
                break;
            case MethodNode method:
                foreach (var s in method.Body) CollectNodes(s, results);
                break;
            case BindStatementNode b:
                if (b.Initializer != null) CollectNodes(b.Initializer, results);
                break;
            case CallExpressionNode call:
                foreach (var a in call.Arguments) CollectNodes(a, results);
                break;
            case LambdaExpressionNode lam:
                if (lam.ExpressionBody != null) CollectNodes(lam.ExpressionBody, results);
                if (lam.StatementBody != null)
                    foreach (var s in lam.StatementBody) CollectNodes(s, results);
                break;
            case ExpressionStatementNode es:
                CollectNodes(es.Expression, results);
                break;
        }
    }

    #endregion
}
