using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Migration;
using Calor.Compiler.Parsing;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// Tests for LINQ support features: decimal literals, array initializers, object initializers,
/// anonymous types, LINQ method chains, and LINQ query syntax.
/// </summary>
public class LinqSupportTests
{
    #region Helpers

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

    private readonly CSharpToCalorConverter _converter = new(new ConversionOptions { Fidelity = ConversionFidelity.Lossy });

    private string GetErrorMessage(ConversionResult result)
    {
        return string.Join("\n", result.Issues.Select(d => d.ToString()));
    }

    #endregion

    #region Feature 1: Decimal Literals

    [Fact]
    public void DecimalLiteral_TypedSyntax_EmitsCorrectly()
    {
        var source = @"
module TestMod TestMod block
  func Test ()
    !
    var decimal:price = 18.0000m
";

        var result = ParseAndEmit(source);

        Assert.Contains("18.0000m", result);
    }

    [Fact]
    public void DecimalLiteral_InlineSuffix_EmitsCorrectly()
    {
        var source = @"
module TestMod TestMod block
  func Test ()
    !
    var decimal:amount = 99.95m
";

        var result = ParseAndEmit(source);

        Assert.Contains("99.95m", result);
    }

    [Fact]
    public void DecimalLiteral_IntegerWithSuffix_EmitsCorrectly()
    {
        var source = @"
module TestMod TestMod block
  func Test ()
    !
    var decimal:count = 42m
";

        var result = ParseAndEmit(source);

        Assert.Contains("42m", result);
    }

    [Fact]
    public void DecimalLiteral_Converter_FromCSharp()
    {
        var csharpSource = """
            decimal price = 18.0000m;
            decimal total = 100m;
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        // The converted Calor source should contain decimal values
        Assert.Contains("18.0000", result.CalorSource);
    }

    #endregion

    #region Feature 2: Array Initializers

    [Fact]
    public void ArrayInitializer_WithArgElements_EmitsCorrectly()
    {
        var source = @"
module TestMod TestMod block
  func Test ()
    !
    let int[]:nums = new int[] { 1, 2, 3 }
";

        var result = ParseAndEmit(source);

        Assert.Contains("new int[]", result);
        Assert.Contains("1, 2, 3", result);
    }

    [Fact]
    public void ArrayInitializer_TypeFirst_EmitsCorrectly()
    {
        // The binding carries the name; the value header carries only type and size.
        var source = @"
module TestMod TestMod block
  func Test ()
    !
    let int[]:nums = new int[3]
";

        var result = ParseAndEmit(source);

        Assert.Contains("new int[3]", result);
    }

    [Fact]
    public void ArrayInitializer_Converter_ImplicitArray()
    {
        var csharpSource = """
            var nums = new[] { 1, 2, 3 };
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
    }

    [Fact]
    public void ArrayInitializer_Converter_BareDoubleArray()
    {
        var csharpSource = """
            double[] arr = { 1.7, 2.3, 1.9 };
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.Contains("new double[] {", result.CalorSource);
        Assert.DoesNotContain("§ERR", result.CalorSource);
    }

    [Fact]
    public void ArrayInitializer_Converter_BareIntArray()
    {
        var csharpSource = """
            int[] nums = { 1, 2, 3, 4, 5 };
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.DoesNotContain("§ERR", result.CalorSource);
    }

    [Fact]
    public void ArrayInitializer_Converter_BareStringArray()
    {
        var csharpSource = """
            string[] names = { "Alice", "Bob" };
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.DoesNotContain("§ERR", result.CalorSource);
    }

    [Fact]
    public void ArrayInitializer_Converter_UseDeclaredTypeOverLiteralInference()
    {
        // int literals in a double[] should infer f64 from declaration, not i32 from literals
        var csharpSource = """
            double[] arr = { 1, 2, 3 };
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.DoesNotContain("§ERR", result.CalorSource);
        Assert.Contains("let double[]:arr = new double[]", result.CalorSource);
    }

    [Fact]
    public void ArrayInitializer_Converter_EmptyArray()
    {
        var csharpSource = """
            int[] arr = { };
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.DoesNotContain("§ERR", result.CalorSource);
        // #1132: an empty initializer is a fresh zero-length array, not the shared
        // Array.Empty<T>() (`new int[0] == new int[0]` is false in C#).
        Assert.Contains("new int[0]", result.CalorSource);
        Assert.DoesNotContain("Array.Empty", result.CalorSource);
    }

    [Fact]
    public void ArrayInitializer_Converter_MultiDimensionalUsesCorrectElementType()
    {
        var csharpSource = """
            int[,] matrix = { { 1, 2 }, { 3, 4 } };
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        // Element type should be inferred from the int[,] declaration. #1132: a bare
        // initializer of a declared int[,] is a rectangular §ARR2D, not a 1-D §ARR of rows.
        Assert.Contains("new int[,]", result.CalorSource);
        Assert.Contains("{ 1, 2 }", result.CalorSource);
        Assert.DoesNotContain("new int[] {", result.CalorSource);
    }

    #endregion

    #region Feature 3: Object Initializers

    [Fact]
    public void ObjectInitializer_BasicProperties_EmitsCorrectly()
    {
        var source = @"
module TestMod TestMod block
  func Test ()
    !
    var Person:p = new Person() { Name = ""John"", Age = 30 }
";

        var result = ParseAndEmit(source);

        Assert.Contains("new Person()", result);
        Assert.Contains("Name = \"John\"", result);
        Assert.Contains("Age = 30", result);
    }

    [Fact]
    public void ObjectInitializer_EmitsInitializerBlock()
    {
        var source = @"
module TestMod TestMod block
  func Test ()
    !
    var Config:cfg = new Config() { Timeout = 30, Enabled = true }
";

        var result = ParseAndEmit(source);

        Assert.Contains("new Config()", result);
        Assert.Contains("Timeout = 30", result);
        Assert.Contains("Enabled = true", result);
    }

    [Fact]
    public void ObjectInitializer_Converter_PreservesProperties()
    {
        var csharpSource = """
            var p = new Person { Name = "Alice", Age = 25 };
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.Contains("new Person(", result.CalorSource);
        Assert.Contains("Name =", result.CalorSource);
        Assert.Contains("Age =", result.CalorSource);
    }

    #endregion

    #region Feature 4: Anonymous Types

    [Fact]
    public void AnonymousType_BasicSyntax_EmitsNewAnonymous()
    {
        var source = @"
module TestMod TestMod block
  func Test ()
    ! alloc
    var obj = new { Name = ""test"", Value = 42 }
";

        var result = ParseAndEmit(source);

        Assert.Contains("new {", result);
        Assert.Contains("Name = \"test\"", result);
        Assert.Contains("Value = 42", result);
    }

    [Fact]
    public void AnonymousType_Converter_FromCSharp()
    {
        var csharpSource = """
            var obj = new { Name = "test", Value = 42 };
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.Contains("new { Name = \"test\", Value = 42 }", result.CalorSource);
        Assert.Contains("Name =", result.CalorSource);
        Assert.Contains("Value =", result.CalorSource);
        Assert.Contains("anonymous-type", result.Context.UsedFeatures);
    }

    #endregion

    #region Feature 5: LINQ Method Chains

    [Fact]
    public void LinqMethodChain_Converter_SimpleWhere()
    {
        var csharpSource = """
            var evens = numbers.Where(n => n % 2 == 0);
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.Contains("Where", result.CalorSource);
    }

    [Fact]
    public void LinqMethodChain_Converter_ChainedCalls()
    {
        var csharpSource = """
            var result = numbers.Where(n => n > 0).Select(n => n * 2);
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        // 0.30: native lambdas are inline expressions, so a chain stays one native call
        // chain (the retired `_chain` temp decomposition and its "linq-method-chain" feature).
        Assert.Contains("(numbers.Where((n) => (n > 0))).Select((n) => (n * 2))", result.CalorSource);
        Assert.DoesNotContain("_chain", result.CalorSource);
        Assert.DoesNotContain(result.Losses, loss => loss.Kind == ConversionLossKind.InteropPreserved);
    }

    [Fact]
    public void LinqMethodChain_Converter_GroupBySelect()
    {
        var csharpSource = """
            var groups = products.GroupBy(p => p.Category).Select(g => g.Key);
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.Contains("GroupBy", result.CalorSource);
        Assert.Contains("Select", result.CalorSource);
    }

    #endregion

    #region Feature 6: LINQ Query Syntax

    [Fact]
    public void LinqQuery_Converter_SimpleWhereSelect()
    {
        // 0.30: a query converts natively only when its range variable resolves (here through
        // System.Linq over a declared array) and its selectors are inline native expressions;
        // otherwise the statement stays C#.
        var csharpSource = """
            using System.Linq;

            var numbers = new[] { 3, 1, 2 };
            var evens = from n in numbers
                        where n % 2 == 0
                        select n + 1;
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.Contains("(numbers.Where((int:n) => ((n % 2) == 0))).Select((int:n) => (n + 1))", result.CalorSource);
        Assert.DoesNotContain("_chain", result.CalorSource);
        Assert.Contains("linq-query", result.Context.UsedFeatures);
        Assert.DoesNotContain(result.Losses, loss => loss.Kind == ConversionLossKind.InteropPreserved);
    }

    [Fact]
    public void LinqQuery_Converter_GroupBy()
    {
        var csharpSource = """
            using System.Linq;

            var numbers = new[] { 3, 1, 2 };
            var grouped = from n in numbers
                          group n by n % 2;
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.Contains("numbers.GroupBy((int:n) => (n % 2))", result.CalorSource);
    }

    [Fact]
    public void LinqQuery_Converter_OrderBy()
    {
        var csharpSource = """
            using System.Linq;

            var numbers = new[] { 3, 1, 2 };
            var sorted = from n in numbers
                         orderby n
                         select n;
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.Contains("numbers.OrderBy((int:n) => n)", result.CalorSource);
    }

    [Fact]
    public void LinqQuery_Converter_OrderByDescending()
    {
        var csharpSource = """
            using System.Linq;

            var numbers = new[] { 3, 1, 2 };
            var sorted = from n in numbers
                         orderby n descending
                         select n;
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.Contains("numbers.OrderByDescending((int:n) => n)", result.CalorSource);
    }

    [Fact]
    public void LinqQuery_Converter_GroupByIntoSelect()
    {
        var csharpSource = """
            var result = from p in products
                         group p by p.Category into g
                         select g.Key;
            """;

        var result = _converter.Convert(csharpSource);

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        Assert.Contains("group p by p.Category into g", result.CalorSource);
        Assert.Contains(result.Losses, loss =>
            loss.Kind == ConversionLossKind.InteropPreserved && loss.Feature == "linq-query");
        Assert.Contains("select g.Key", result.CalorSource);
    }

    #endregion

    #region Feature Support Level

    [Fact]
    public void FeatureSupport_LinqMethod_IsFullySupported()
    {
        Assert.True(FeatureSupport.IsFullySupported("linq-method"));
    }

    [Fact]
    public void FeatureSupport_LinqQuery_ReportsPartialNativeSupport()
    {
        Assert.False(FeatureSupport.IsFullySupported("linq-query"));
        Assert.Equal(SupportLevel.Partial, FeatureSupport.GetSupportLevel("linq-query"));
    }

    [Fact]
    public void FeatureSupport_ArrayInitializer_IsFullySupported()
    {
        Assert.True(FeatureSupport.IsFullySupported("array-initializer"));
    }

    [Fact]
    public void FeatureSupport_ObjectInitializer_IsFullySupported()
    {
        Assert.True(FeatureSupport.IsFullySupported("object-initializer"));
    }

    [Fact]
    public void FeatureSupport_AnonymousType_IsFullySupported()
    {
        Assert.True(FeatureSupport.IsFullySupported("anonymous-type"));
    }

    #endregion
}
