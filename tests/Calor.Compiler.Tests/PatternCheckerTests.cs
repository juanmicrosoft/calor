using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Formatting;
using Calor.Compiler.Parsing;
using Calor.Compiler.TypeChecking;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

public class PatternCheckerTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Pets = """
        module Pets
          record Cat (int:Age)
          record Dog (int:Age)
          record Bird (int:Age)
          union Pet (Cat, Dog, Bird)
        """;

    [Fact]
    public void Union_FormatsAndReparsesExistingCaseTypes()
    {
        var formatter = new CalorFormatter();
        var source = Pets.Replace("  union Pet (Cat, Dog, Bird)", "  union Pet (Cat, Dog, Bird)   ");
        var formatted = formatter.FormatSource(source, "pets.calr");
        Assert.True(formatted.Success, string.Join("\n", formatted.Errors));
        Assert.False(formatted.UsedConservativeFallback, formatted.ConservativeFallbackReason);
        Assert.NotEqual(source, formatted.Formatted);
        var module = Parse(formatted.Formatted);
        var canonical = formatter.Format(module);
        Assert.Contains("union Pet (Cat, Dog, Bird)", canonical);
        Assert.Equal(canonical, formatter.Format(Parse(canonical)));

        static ModuleNode Parse(string source)
        {
            var diagnostics = new DiagnosticBag();
            var ast = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
            Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Select(d => d.Message)));
            var union = Assert.Single(ast.Items.OfType<UnionTypeDefinitionNode>());
            Assert.Equal("Pet", union.Name);
            Assert.Equal(["Cat", "Dog", "Bird"], union.Variants.Select(v => v.Name));
            return ast;
        }
    }

    [Theory]
    [InlineData("()")]
    [InlineData("(Cat, Cat)")]
    [InlineData("(Cat,)")]
    [InlineData("(Cat Dog)")]
    public void Union_RejectsMalformedCases(string cases)
    {
        var diagnostics = new DiagnosticBag();
        new Parser(new Lexer($"module Pets\n  union Pet {cases}", diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.True(diagnostics.HasErrors);
    }

    [Fact]
    public void Union_FormatterDoesNotWaiveUnrelatedGeneratedErrors()
    {
        const string source = "module Pets\n  union Pet (Cat, MissingType)   \n  record Cat (int:Age)\n";
        var formatted = new CalorFormatter().FormatSource(source, "pets.calr");
        Assert.True(formatted.UsedConservativeFallback);
        Assert.Equal(source, formatted.Formatted);
        Assert.Contains("Roslyn", formatted.ConservativeFallbackReason);
    }

    [Theory]
    [InlineData("Bird b", true)]
    [InlineData("_", true)]
    [InlineData("Bird b when (b.Age > 0)", false)]
    [InlineData("Bird { Age: 1 }", false)]
    [InlineData("Bird.Ages", false)]
    [InlineData("Bird { Age: _ }", true)]
    [InlineData("_ when (false)", false)]
    [InlineData("bird b", false)]
    public void Union_ExpressionCountsOnlyCompleteCases(string last, bool exhaustive)
    {
        var source = Pets + "\n" + $$"""
              func Identify public (Pet:p) → int
                !
                return match p
                  case Cat c → 1
                  case Dog d → 2
                  case {{last}} → 3
            """;
        var result = CompileNativeUnion(source);
        if (exhaustive)
            Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Select(d => d.Message)));
        else
            Assert.Contains(result.Diagnostics.Errors, d => d.Code == DiagnosticCode.NonExhaustiveMatch
                && d.Message.EndsWith("Missing cases: Bird", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("(or Cat _ Dog _)", "Bird")]
    [InlineData("(or Cat _ Dog _) when (false)", "Cat, Dog, Bird")]
    [InlineData("(or (or Cat _ Dog _) Bird _)", null)]
    [InlineData("(or Cat _ _)", null)]
    [InlineData("(or Cat _ _) when (false)", "Cat, Dog, Bird")]
    public void Union_DisjunctiveArmCoversOnlyUnguardedAlternatives(string arm, string? missing)
    {
        var result = CompileNativeUnion(Pets + "\n" + $$"""
              func Identify public (Pet:p) → int
                !
                return match p
                  case {{arm}} → 1
            """);
        if (missing == null)
            Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
        else
        {
            var error = Assert.Single(result.Diagnostics.Errors);
            Assert.Equal(DiagnosticCode.NonExhaustiveMatch, error.Code);
            Assert.EndsWith($"Missing cases: {missing}", error.Message);
        }
    }

    [Fact]
    public void Union_StatementUsesBoundLocalNotSameNamedBool()
    {
        var source = Pets + "\n" + """
              func Count public (Pet:value) → void
                !
                let p = value
                match p
                  case Cat c
                    return
                  case Dog d
                    return
              func Other public (bool:p) → void
                !
                match p
                  case true
                    return
            """;
        var result = Program.Compile(source, "pets.calr", new CompilationOptions { EnableTypeChecking = false });
        var error = Assert.Single(result.Diagnostics.Errors);
        Assert.Equal(DiagnosticCode.NonExhaustiveMatch, error.Code);
        Assert.Contains("Bird", error.Message);
    }

    [Fact]
    public void Union_CallResultReportsActualMissingCases()
    {
        var source = Pets + "\n" + """
              func Identity (Pet:p) → Pet
                !
                return p
              func Identify public (Pet:p) → int
                !
                return match Identity(p)
                  case Dog d → 2
            """;
        var result = Program.Compile(source, "pets.calr", new CompilationOptions());
        var error = Assert.Single(result.Diagnostics.Errors);
        Assert.Equal(DiagnosticCode.NonExhaustiveMatch, error.Code);
        Assert.EndsWith("Missing cases: Cat, Bird", error.Message);
    }

    [Theory]
    [InlineData("Bird b")]
    [InlineData("_")]
    public void Union_StatementCoversAllCases(string last)
    {
        var source = Pets + "\n" + $$"""
              func Count public (Pet:value) → void
                !
                match value
                  case Cat c
                    return
                  case Dog d
                    return
                  case {{last}}
                    return
            """;
        var result = CompileNativeUnion(source);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Select(d => d.Message)));
    }

    private static CompilationResult CompileNativeUnion(string source) =>
        Program.Compile(source, "pets.calr", new CompilationOptions
        {
            TargetLanguageVersion = LanguageVersion.CSharp15,
            DeferGeneratedOutputValidation = Environment.Version.Major < 11
        });

    [Fact]
    public void Union_LanguageVersionDoesNotSupplyMissingRuntimeTypes()
    {
        var result = Program.Compile("""
            module Scalars Example
              [@assembly:System.CLSCompliant(false)]
              union Scalar (int, string)
            """, "scalars.calr", new CompilationOptions { TargetLanguageVersion = LanguageVersion.CSharp15 });
        var root = CSharpSyntaxTree.ParseText(result.GeneratedCode, new CSharpParseOptions(LanguageVersion.CSharp15))
            .GetCompilationUnitRoot();
        Assert.Equal("[assembly: System.CLSCompliant(false)]", Assert.Single(root.AttributeLists).ToString());
        var ns = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.CSharp.Syntax.BaseNamespaceDeclarationSyntax>(
            Assert.Single(root.Members));
        Assert.Equal("Example", ns.Name.ToString());
        Assert.Equal("public union Scalar(int, string);", Assert.Single(ns.Members).ToString());
        if (Environment.Version.Major < 11)
        {
            Assert.Contains(result.Diagnostics.Errors, d => d.Code == DiagnosticCode.CodeGenCompilationError
                && d.Message.Contains("CS0518") && d.Message.Contains("IUnion"));
            Assert.Contains(result.Diagnostics.Errors, d => d.Code == DiagnosticCode.CodeGenCompilationError
                && d.Message.Contains("CS0656") && d.Message.Contains("UnionAttribute"));
        }
        else
            Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
    }

    [Fact]
    public void Union_NativeCasesAndWildcardDispatchOnExistingTypes()
    {
        var result = CompileNativeUnion(Pets + "\n" + """
              func Identify public (Pet:p) → int
                !
                return match p
                  case Cat c → c.Age
                  case Dog d → d.Age
                  case Bird b → b.Age
              func Other public (Pet:p) → int
                !
                return match p
                  case Cat c → c.Age
                  case _ → -1
            """);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
        Assert.Contains("public union Pet(Cat, Dog, Bird);", result.GeneratedCode);
        Assert.DoesNotContain(" : Pet", result.GeneratedCode);
        Assert.Contains("Cat c =>", result.GeneratedCode);
        Assert.Contains("_ =>", result.GeneratedCode);
        var syntax = CSharpSyntaxTree.ParseText(result.GeneratedCode + """

            public static class Consumer
            {
                public static int[] Run() => [
                    GlobalModule.Identify(new Cat(1)), GlobalModule.Identify(new Dog(12)),
                    GlobalModule.Identify(new Bird(23)), GlobalModule.Other(new Cat(4)),
                    GlobalModule.Other(new Dog(5)), GlobalModule.Other(new Bird(6))
                ];
            }
            """, new CSharpParseOptions(LanguageVersion.CSharp15));
        Assert.Empty(syntax.GetDiagnostics());
        output.WriteLine($"Union consumer host: {Environment.Version}");
        if (Environment.Version.Major < 11)
            return;

        var compilation = CSharpCompilation.Create($"Pets_{Guid.NewGuid():N}", [syntax],
            GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        var consumer = System.Reflection.Assembly.Load(stream.ToArray()).GetType("Consumer")!;
        Assert.Equal(new[] { 1, 12, 23, 4, -1, -1 }, Assert.IsType<int[]>(consumer.GetMethod("Run")!.Invoke(null, null)));
    }

    [Theory]
    [InlineData(LanguageVersion.Default)]
    [InlineData(LanguageVersion.CSharp14)]
    public void Union_GenerationDoesNotRedeclareExistingRecords(LanguageVersion version)
    {
        var result = Program.Compile(Pets, "pets.calr", new CompilationOptions { TargetLanguageVersion = version });
        Assert.Equal(DiagnosticCode.UnionEmissionUnsupported, Assert.Single(result.Diagnostics.Errors).Code);
        Assert.Empty(result.GeneratedCode);
    }

    [Fact]
    public void Union_IsAnIdentifierAndBoolParameterMissingCaseIsAWarning()
    {
        // #1800 recorded "warning in this edition" for making the bool check effective
        // (docs/design/0.32-breaking-window.md): the match is reported and still compiles.
        var result = Program.Compile("""
            module BoolProbe
              func union public (bool:union) → void
                !
                match union
                  case true
                    return
            """, "probe.calr", new CompilationOptions());
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Select(d => d.Message)));
        var warning = Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.NonExhaustiveMatch);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.EndsWith("Missing cases: false", warning.Message);
    }

    private static DiagnosticBag Check(string cases)
    {
        var source = """
            module Test
              func Test public (bool:x) → int
                !
                match x
            """ + "\n" + cases;
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Select(d => d.Message)));
        var typeEnv = new TypeEnvironment();
        typeEnv.DefineVariable("x", PrimitiveType.Bool);
        new PatternChecker(diagnostics, typeEnv).Check(module);
        return diagnostics;
    }

    [Fact]
    public void Check_BoolExhaustive_NoWarning()
    {
        var diagnostics = Check("      case true\n        return 1\n      case false\n        return 0");
        Assert.DoesNotContain(diagnostics, d => d.Code == DiagnosticCode.NonExhaustiveMatch);
    }

    [Theory]
    [InlineData("false", "true")]
    [InlineData("true", "false")]
    public void Check_BoolMissingBranch_ReportsNonExhaustiveError(string covered, string missing)
    {
        var diagnostics = Check($"      case {covered}\n        return 0");
        var diagnostic = Assert.Single(diagnostics.Where(d => d.Code == DiagnosticCode.NonExhaustiveMatch));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(missing, diagnostic.Message);
    }

    [Theory]
    [InlineData("_")]
    [InlineData("y")]
    public void Check_CatchAllMakesExhaustive(string pattern)
    {
        var diagnostics = Check($"      case {pattern}\n        return 0");
        Assert.DoesNotContain(diagnostics, d => d.Code == DiagnosticCode.NonExhaustiveMatch);
    }

    [Fact]
    public void Check_PatternAfterWildcard_ReportsUnreachable()
    {
        var diagnostics = Check("      case _\n        return 0\n      case true\n        return 1");
        Assert.Contains(diagnostics, d => d.Code == DiagnosticCode.UnreachablePattern);
    }

    [Fact]
    public void Check_DuplicateLiteralPattern_ReportsDuplicate()
    {
        var diagnostics = Check("      case true\n        return 1\n      case true\n        return 2\n      case _\n        return 0");
        Assert.Contains(diagnostics, d => d.Code == DiagnosticCode.DuplicatePattern);
    }

    [Theory]
    [InlineData("§SM _")]
    [InlineData("§NN")]
    [InlineData("§OK _")]
    [InlineData("§ERR _")]
    public void RemovedPatterns_AreRejectedBeforeExhaustivenessAnalysis(string pattern)
    {
        var source = $$"""
            module RemovedPatterns
              func Probe public (object:value) → int
                !
                return match value
                  case {{pattern}} → 1
                  case _ → 0
            """;
        var diagnostics = new DiagnosticBag();
        new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.True(diagnostics.HasErrors);
    }
}
