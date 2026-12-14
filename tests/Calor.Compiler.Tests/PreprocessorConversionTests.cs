using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Migration;
using Calor.Compiler.Migration.Project;
using Calor.Compiler.Parsing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// Tests for preprocessor directive (#if/#else/#endif) conversion from C# to Calor.
/// Validates that trivia-based preprocessor regions retain native pp blocks and their branches.
/// </summary>
public class PreprocessorConversionTests
{
    private static string ConvertToCalor(string csharpSource)
    {
        var converter = new CSharpToCalorConverter();
        var result = converter.Convert(csharpSource);
        Assert.True(result.Success, GetErrorMessage(result));
        Assert.NotNull(result.CalorSource);
        var emitter = new CalorEmitter();
        return emitter.Emit(result.Ast!);
    }

    private static string CompileCalorToCSharp(string calorSource)
    {
        var diagnostics = new DiagnosticBag();
        var lexer = new Lexer(calorSource, diagnostics);
        var tokens = lexer.TokenizeAllForParser();
        var parser = new Parser(tokens, diagnostics);
        var module = parser.Parse();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Select(d => d.Message)));

        var emitter = new CSharpEmitter();
        return emitter.Emit(module);
    }

    private static string GetErrorMessage(ConversionResult result)
    {
        if (result.Success) return string.Empty;
        return string.Join("\n", result.Issues.Select(i => $"[{i.Severity}] {i.Message}"));
    }

    private static void AssertPreprocessorBlock(string calor, string condition)
    {
        var diagnostics = new DiagnosticBag();
        var tokens = new Lexer(calor, diagnostics).TokenizeAll();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        Assert.Contains(tokens, token => token.Kind == TokenKind.Preprocessor
            && token.Value is string text
            && (text.Trim() == condition || text.Trim() == "elif " + condition));
        var directives = CSharpSyntaxTree.ParseText(CompileCalorToCSharp(calor))
            .GetRoot().DescendantTrivia().Select(trivia => trivia.GetStructure())
            .OfType<DirectiveTriviaSyntax>();
        var start = Assert.Single(directives, directive =>
            directive is IfDirectiveTriviaSyntax first && first.Condition.ToString() == condition
            || directive is ElifDirectiveTriviaSyntax next && next.Condition.ToString() == condition);
        Assert.IsType<EndIfDirectiveTriviaSyntax>(start.GetRelatedDirectives().Last());
    }

    [Fact]
    public void Converter_SimpleIfEndif_ProducesPreprocessorBlock()
    {
        var csharp = @"
public class Test
{
    public void M()
    {
#if DEBUG
        var x = 1;
#endif
    }
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "DEBUG");
    }

    [Fact]
    public void Converter_IfElseEndif_PreservesBothBranches()
    {
        var csharp = @"
public class Test
{
    public void M()
    {
#if DEBUG
        var x = 1;
#else
        var x = 2;
#endif
    }
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "DEBUG");
        Assert.Contains("pp else", calor);
    }

    [Fact]
    public void Converter_CustomCondition_PreservesConditionText()
    {
        var csharp = @"
public class Test
{
    public void M()
    {
#if NET8_0_OR_GREATER
        var x = 1;
#endif
    }
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "NET8_0_OR_GREATER");
    }

    [Fact]
    public void Converter_PreprocessorDirective_RoundTripsCalorToCSharp()
    {
        // Verify the Calor parser and C# emitter can round-trip preprocessor blocks
        var calor = @"
module Test Test
  class Test
    func M () → void
      !
      pp DEBUG
        let x = 1
";
        var csharp = CompileCalorToCSharp(calor);
        Assert.Contains("#if DEBUG", csharp);
        Assert.Contains("#endif", csharp);
    }

    [Fact]
    public void Converter_FullyDisabledIf_RecoverBodyFromTrivia()
    {
        // When no symbol is defined and there's no #else, the entire #if body
        // is DisabledTextTrivia — verify it's recovered as a native pp block
        var csharp = @"
public class Test
{
    public void M()
    {
#if SOME_UNDEFINED_SYMBOL
        var x = 42;
#endif
    }
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "SOME_UNDEFINED_SYMBOL");
        // The body should contain a reference to x (may be raw text or bind depending on trivia recovery)
        Assert.True(calor.Contains("let x") || calor.Contains("var x") || calor.Contains("x = 42"),
            $"Expected disabled block to contain x declaration. Output: {calor}");
    }

    [Fact]
    public void Converter_NestedIf_OuterRegionContainsInnerContent()
    {
        // Nested #if inside outer #if — the outer region should encompass the inner
        // Without symbols defined, the entire thing is disabled text on the close brace
        var csharp = @"
public class Test
{
    public void M()
    {
#if NET8_0_OR_GREATER
        var x = 1;
#if DEBUG
        var y = 2;
#endif
        var z = 3;
#endif
    }
}";
        var calor = ConvertToCalor(csharp);
        // Should have an outer PP block for NET8_0_OR_GREATER
        AssertPreprocessorBlock(calor, "NET8_0_OR_GREATER");
    }

    [Fact]
    public void Converter_IfElseEndif_ElseBranchPreservesStatements()
    {
        // Verify that the #else branch body content is actually preserved
        var csharp = @"
public class Test
{
    public int M()
    {
#if DEBUG
        return 1;
#else
        return 2;
#endif
    }
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "DEBUG");
        Assert.Contains("pp else", calor);
        var generated = CompileCalorToCSharp(calor);
        Assert.Contains("return 1", generated);
        Assert.Contains("return 2", generated);
    }

    [Fact]
    public void Converter_IfElifEndif_ProducesNestedPreprocessorBlocks()
    {
        // #if/#elif/#endif retain the conditional branch chain.
        var csharp = @"
public class Test
{
    public int M()
    {
#if DEBUG
        return 1;
#elif TRACE
        return 2;
#else
        return 3;
#endif
    }
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "DEBUG");
        AssertPreprocessorBlock(calor, "TRACE");
    }

    [Fact]
    public void Converter_IfElifElseEndif_PreservesAllBranches()
    {
        // #if/#elif/#else/#endif retain all three branches.
        var csharp = @"
public class Test
{
    public int M()
    {
#if NET8_0_OR_GREATER
        return 1;
#elif NET6_0_OR_GREATER
        return 2;
#else
        return 3;
#endif
    }
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "NET8_0_OR_GREATER");
        AssertPreprocessorBlock(calor, "NET6_0_OR_GREATER");
        var generated = CompileCalorToCSharp(calor);
        Assert.Contains("return 1", generated);
        Assert.Contains("return 2", generated);
        Assert.Contains("return 3", generated);
    }

    [Fact]
    public void Converter_IfElifElseEndif_RoundTripsCalorToCSharp()
    {
        // Verify nested pp blocks round-trip back to C# #if/#else/#endif.
        var calor = @"
module Test Test
  class Test
    func M () → int
      !
      pp NET8_0_OR_GREATER
        return 1
      pp else
        pp NET6_0_OR_GREATER
          return 2
        pp else
          return 3
";
        var csharp = CompileCalorToCSharp(calor);
        // The C# output should have the nested #if structure
        Assert.Contains("#if NET8_0_OR_GREATER", csharp);
        Assert.Contains("#if NET6_0_OR_GREATER", csharp);
        // Count #endif — should have at least 2
        var endifCount = csharp.Split("#endif").Length - 1;
        Assert.True(endifCount >= 2, $"Expected at least 2 #endif, got {endifCount}");
    }

    // ========================
    // Member-level preprocessor tests
    // ========================

    [Fact]
    public void Converter_MemberLevelIf_ProducesPreprocessorBlock()
    {
        var csharp = @"
public class Test
{
#if DEBUG
    public void DebugMethod() { }
#endif
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "DEBUG");
    }

    [Fact]
    public void Converter_MemberLevelIfElse_PreservesBothBranches()
    {
        var csharp = @"
public class Test
{
#if DEBUG
    private int _debugField;
#else
    private int _releaseField;
#endif
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "DEBUG");
        Assert.Contains("pp else", calor);
    }

    [Fact]
    public void Converter_MemberLevelMultipleMembers_GroupedInBlock()
    {
        var csharp = @"
public class Test
{
#if DEBUG
    private int _debugField;
    public void DebugMethod() { }
#endif
    public void AlwaysPresent() { }
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "DEBUG");
        // The always-present method should NOT be inside the PP block
        Assert.Contains("AlwaysPresent", calor);
    }

    [Fact]
    public void Converter_MemberLevelIfElif_ProducesNestedBlocks()
    {
        var csharp = @"
public class Test
{
#if NET8_0_OR_GREATER
    public void NetEight() { }
#elif NET6_0_OR_GREATER
    public void NetSix() { }
#else
    public void Legacy() { }
#endif
}";
        var result = new CSharpToCalorConverter().Convert(csharp);
        Assert.True(result.Success, GetErrorMessage(result));
        var calor = new CalorEmitter().Emit(result.Ast!);
        AssertPreprocessorBlock(calor, "NET8_0_OR_GREATER");
        AssertPreprocessorBlock(calor, "NET6_0_OR_GREATER");
    }

    [Fact]
    public void Converter_MemberLevelDisabledRecovery_ParsesMembers()
    {
        // When no symbol is defined, the #if body is all disabled text
        // The converter should re-parse it and recover the members
        var csharp = @"
public class Test
{
#if SOME_UNDEFINED_SYMBOL
    public void DisabledMethod() { }
#endif
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "SOME_UNDEFINED_SYMBOL");
    }

    [Fact]
    public void Converter_MemberLevelPP_RoundTripsCalorToCSharp()
    {
        var calor = @"
module Test Test
  class Test
    pp DEBUG
      func DebugMethod () → void
        !
";
        var csharp = CompileCalorToCSharp(calor);
        Assert.Contains("#if DEBUG", csharp);
        Assert.Contains("#endif", csharp);
        Assert.Contains("DebugMethod", csharp);
    }

    [Fact]
    public void Converter_StructMemberLevelIf_Works()
    {
        var csharp = @"
public struct TestStruct
{
#if DEBUG
    public int DebugValue;
#endif
    public int AlwaysValue;
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "DEBUG");
        Assert.Contains("AlwaysValue", calor);
    }

    [Fact]
    public void Converter_MixedStatementAndMemberPP_BothWork()
    {
        var csharp = @"
public class Test
{
#if DEBUG
    private int _debugField;
#endif
    public int M()
    {
#if DEBUG
        return 1;
#else
        return 2;
#endif
    }
}";
        var calor = ConvertToCalor(csharp);
        // Should have PP blocks at both member and statement level
        var ppCount = new Lexer(calor, new DiagnosticBag()).TokenizeAll()
            .Count(token => token.Kind == TokenKind.Preprocessor
                && token.Value is string text && text.Trim() == "DEBUG");
        Assert.True(ppCount >= 2, $"Expected at least 2 native pp DEBUG blocks, got {ppCount}. Output:\n{calor}");
    }

    [Fact]
    public void Converter_MemberLevelActiveBranch_PreservesActiveMembers()
    {
        // Use #if true so Roslyn parses the #if body as active (real parsed members)
        // This exercises the path where ActiveStart < ActiveEnd in ExtractMemberPreprocessorRegions
        var csharp = @"
public class Test
{
#if true
    public int ActiveField;
    public void ActiveMethod() { }
#else
    public int InactiveField;
#endif
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "true");
        Assert.Contains("pp else", calor);
        // Active members should be present
        Assert.Contains("ActiveField", calor);
        Assert.Contains("ActiveMethod", calor);
        // Inactive member should also be recovered from disabled text
        Assert.Contains("InactiveField", calor);
    }

    [Fact]
    public void Converter_MemberLevelActiveBranchMultiple_GroupsCorrectly()
    {
        // #if true wrapping 2 members + an unconditional member after
        var csharp = @"
public class Test
{
#if true
    public int ConditionalField;
#endif
    public int AlwaysField;
}";
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "true");
        Assert.Contains("ConditionalField", calor);
        Assert.Contains("AlwaysField", calor);
    }

    [Fact]
    public void Converter_ActiveMemberBranchBeforeFollowingMember_PreservesInactiveBranch()
    {
        const string csharp = """
            public class Test
            {
            #if true
                public int ActiveField;
            #else
                public int InactiveField;
            #endif
                public int TailField;
            }
            """;

        var result = new CSharpToCalorConverter().Convert(csharp, "MemberTrailing.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains("ActiveField", result.CalorSource);
        Assert.Contains("InactiveField", result.CalorSource);
        Assert.Contains("TailField", result.CalorSource);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.True(
            generated.IndexOf("#if true", StringComparison.Ordinal)
            < generated.IndexOf("TailField", StringComparison.Ordinal));
    }

    [Fact]
    public void Converter_RealisticHumanizerPattern_MemberLevelPP_FullRoundTrip()
    {
        // Realistic pattern from Humanizer-style code: platform-specific implementations
        // with properties, fields, and methods guarded by #if
        var csharp = @"
using System;

public static class NumberToWordsExtension
{
    private static readonly string[] UnitsMap = { ""zero"", ""one"", ""two"" };

#if NET6_0_OR_GREATER
    public static string ToWords(this int number)
    {
        return UnitsMap[number];
    }

    public static ReadOnlySpan<char> ToWordsSpan(this int number)
    {
        return UnitsMap[number].AsSpan();
    }
#else
    public static string ToWords(this int number)
    {
        return UnitsMap[number];
    }
#endif

    public static string Format(int value)
    {
        return value.ToString();
    }
}";
        // Step 1: Convert C# to Calor
        var calor = ConvertToCalor(csharp);

        // Should have member-level PP block
        AssertPreprocessorBlock(calor, "NET6_0_OR_GREATER");
        Assert.Contains("pp else", calor);

        // Unconditional members should still be present
        Assert.Contains("UnitsMap", calor);
        Assert.Contains("Format", calor);

        // Step 2: Round-trip back to C#
        var csharpOutput = CompileCalorToCSharp(calor);

        // C# output should have the #if structure
        Assert.Contains("#if NET6_0_OR_GREATER", csharpOutput);
        Assert.Contains("#endif", csharpOutput);
        Assert.Contains("Format", csharpOutput);
    }

    [Fact(Timeout = 10_000)]
    public void Converter_AdjacentIfBlocks_DoesNotHang()
    {
        // Adjacent #if blocks where the second starts immediately after the first ends.
        // This previously caused an infinite loop when endIdx == i in ExtractPreprocessorRegions.
        var csharp = @"
public class Test
{
    public void M()
    {
#if DEBUG
        var x = 1;
#endif
#if TRACE
        var y = 2;
#endif
    }
}";
        // The primary assertion: conversion completes without hanging (10s timeout)
        var calor = ConvertToCalor(csharp);
        // At least the first #if should be captured
        AssertPreprocessorBlock(calor, "DEBUG");
    }

    [Fact]
    public void Converter_ActiveStatementBranchBeforeFollowingStatement_PreservesInactiveBranch()
    {
        const string csharp = """
            public class Test
            {
                public int Value()
                {
            #if true
                    int value = 1;
            #else
                    int value = 2;
            #endif
                    return value;
                }
            }
            """;

        var result = new CSharpToCalorConverter().Convert(csharp, "StatementTrailing.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Contains("value = 1", generated);
        Assert.Contains("value = 2", generated);
        Assert.True(
            generated.IndexOf("#endif", StringComparison.Ordinal)
            < generated.IndexOf("return value", StringComparison.Ordinal));
    }

    [Fact(Timeout = 10_000)]
    public void Converter_AdjacentMemberLevelIfBlocks_DoesNotHang()
    {
        // Adjacent #if blocks at member level — previously could stall
        // in ExtractMemberPreprocessorRegions.
        var csharp = @"
public class Test
{
#if DEBUG
    public void DebugOnly() { }
#endif
#if RELEASE
    public void ReleaseOnly() { }
#endif
    public void Always() { }
}";
        // The primary assertion: conversion completes without hanging (10s timeout)
        var calor = ConvertToCalor(csharp);
        AssertPreprocessorBlock(calor, "DEBUG");
        Assert.Contains("Always", calor);
    }

    [Fact(Timeout = 10_000)]
    public void Converter_IfInsideSwitchCase_DoesNotHang()
    {
        // #if inside a switch/case — a pattern found in Newtonsoft.Json that caused hangs.
        // The switch itself may be emitted as a CSharpInteropBlock, but conversion must complete.
        var csharp = @"
public class Test
{
    public int M(int x)
    {
        switch (x)
        {
            case 1:
#if DEBUG
                return 10;
#else
                return 11;
#endif
            default:
                return 0;
        }
    }
}";
        // The primary assertion: conversion completes without hanging (10s timeout)
        var calor = ConvertToCalor(csharp);
        Assert.NotNull(calor);
    }

    [Fact]
    public void Converter_NestedMemberAndStatementPP_BothLevelsCompose()
    {
        // Member-level #if wrapping a method whose body contains a statement-level #if.
        // Both levels must retain their conditional ownership.
        var csharp = @"
public class Test
{
#if NET6_0_OR_GREATER
    public int Compute(int x)
    {
#if DEBUG
        return x * 2;
#else
        return x;
#endif
    }
#endif
}";
        var calor = ConvertToCalor(csharp);

        // Nested conditional ownership is conservatively retained in one complete
        // type boundary rather than detached nested blocks.
        Assert.Contains("raw ", calor);
        Assert.Contains("#if NET6_0_OR_GREATER", calor);
        Assert.Contains("#if DEBUG", calor);

        // Round-trip: parse Calor back to C#
        var csharpOutput = CompileCalorToCSharp(calor);
        Assert.Contains("#if NET6_0_OR_GREATER", csharpOutput);
        Assert.Contains("#endif", csharpOutput);
    }

    [Fact]
    public void Converter_DefaultOptions_PreserveFalseAndElseBranches()
    {
        const string csharp = """
            public class Test
            {
                public int Value()
                {
            #if false
                    return 1;
            #else
                    return 2;
            #endif
                }
            }
            """;

        var result = new CSharpToCalorConverter().Convert(csharp, "Default.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Equal(PreprocessorConversionMode.PreserveAllBranches, result.Metadata.PreprocessorMode);
        AssertPreprocessorBlock(result.CalorSource!, "false");
        Assert.Contains("pp else", result.CalorSource);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Contains("return 1", generated);
        Assert.Contains("return 2", generated);
        Assert.DoesNotContain(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.PreprocessorStripped);
    }

    [Fact]
    public void Converter_ParseOptionsAndSymbols_AreAppliedAndRecorded()
    {
        const string csharp = """
            #if BASE && EXTRA
            public class Enabled { }
            #else
            public class Disabled { }
            #endif
            """;
        var parseOptions = new CSharpParseOptions(
            LanguageVersion.CSharp13,
            DocumentationMode.Diagnose,
            SourceCodeKind.Regular,
            ["BASE"]);

        var result = new CSharpToCalorConverter(new ConversionOptions
        {
            ParseOptions = parseOptions,
            DefinedSymbols = ["EXTRA"],
            Configuration = "Custom"
        }).Convert(csharp, "Symbols.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Equal("CSharp13", result.Metadata.LanguageVersion);
        Assert.Equal("Diagnose", result.Metadata.DocumentationMode);
        Assert.Equal("Regular", result.Metadata.SourceCodeKind);
        Assert.Equal("Custom", result.Metadata.Configuration);
        Assert.Equal(["BASE", "EXTRA"], result.Metadata.DefinedSymbols);
        Assert.Contains("Enabled", result.CalorSource);
        Assert.Contains("Disabled", result.CalorSource);
    }

    [Fact]
    public void Converter_SelectedBranchLossy_UsesRoslynAndRecordsEveryRemovedDirective()
    {
        const string csharp = """
            #if FEATURE
            public class Selected { }
            #elif OTHER
            public class Other { }
            #else
            public class Fallback { }
            #endif
            """;

        var result = new CSharpToCalorConverter(new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy,
            PreprocessorMode = PreprocessorConversionMode.SelectActiveBranchLossy,
            DefinedSymbols = ["FEATURE"]
        }).Convert(csharp, "Selected.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains("Selected", result.CalorSource);
        Assert.DoesNotContain("Other", result.CalorSource);
        Assert.DoesNotContain("Fallback", result.CalorSource);
        Assert.DoesNotContain(
            new Lexer(result.CalorSource!, new DiagnosticBag()).TokenizeAll(),
            token => token.Kind == TokenKind.Preprocessor);
        Assert.Equal(4, result.Losses.Count(
            loss => loss.Kind == ConversionLossKind.PreprocessorStripped));
        Assert.Equal(
            PreprocessorConversionMode.SelectActiveBranchLossy,
            result.Metadata.PreprocessorMode);
    }

    [Fact]
    public void Converter_SelectedBranchMode_RequiresLossyFidelity()
    {
        var result = new CSharpToCalorConverter(new ConversionOptions
        {
            PreprocessorMode = PreprocessorConversionMode.SelectActiveBranchLossy
        }).Convert("#if true\nclass C { }\n#endif");

        Assert.False(result.Success);
        Assert.Contains(
            result.Issues,
            issue => issue.Feature == "preprocessor-selected-branch");
    }

    [Fact]
    public void Converter_SelectedBranchCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var converter = new CSharpToCalorConverter(new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy,
            PreprocessorMode =
                PreprocessorConversionMode.SelectActiveBranchLossy
        });

        Assert.ThrowsAny<OperationCanceledException>(
            () => converter.Convert(
                "#if true\nclass C { }\n#endif",
                "Cancelled.cs",
                cts.Token));
    }

    [Fact]
    public void Converter_ConditionalPartialDeclarations_PreserveBothApiShapes()
    {
        const string csharp = """
            #if FEATURE
            public partial class PartialApi
            {
                public int FeatureValue() => 1;
            }
            #else
            public partial class PartialApi
            {
                public int FallbackValue() => 2;
            }
            #endif
            """;

        var result = new CSharpToCalorConverter().Convert(csharp, "Partial.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);

        var feature = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "feature.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["FEATURE"]
            });
        var fallback = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "fallback.g.cs")],
            new GeneratedCSharpCompilationContext());

        Assert.True(feature.CompilationSuccess, string.Join("\n", feature.FormattedCompilationErrors));
        Assert.True(fallback.CompilationSuccess, string.Join("\n", fallback.FormattedCompilationErrors));
        Assert.Contains("FeatureValue", generated);
        Assert.Contains("FallbackValue", generated);
    }

    [Fact]
    public void Converter_ConditionalInterfaceMembers_PreserveBothBranches()
    {
        const string csharp = """
            public interface IConditional
            {
            #if FEATURE
                int FeatureValue();
            #else
                string FallbackValue();
            #endif
            }
            """;

        var result = new CSharpToCalorConverter().Convert(csharp, "Interface.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        AssertPreprocessorBlock(result.CalorSource!, "FEATURE");
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Contains("FeatureValue", generated);
        Assert.Contains("FallbackValue", generated);
        var feature = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "interface-feature.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["FEATURE"]
            });
        var fallback = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "interface-fallback.g.cs")],
            new GeneratedCSharpCompilationContext());
        Assert.True(feature.CompilationSuccess, string.Join("\n", feature.FormattedCompilationErrors));
        Assert.True(fallback.CompilationSuccess, string.Join("\n", fallback.FormattedCompilationErrors));
    }

    [Fact]
    public void Converter_PragmaWarningScope_IsPreservedForWarningsAsErrors()
    {
        const string csharp = """
            #pragma warning disable CS0169
            public class WarningScope
            {
                private int _unused;
            }
            #pragma warning restore CS0169
            """;

        var result = new CSharpToCalorConverter().Convert(csharp, "Pragma.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "pragma.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                TreatWarningsAsErrors = true
            });

        Assert.Contains("#pragma warning disable CS0169", generated);
        Assert.Contains("#pragma warning restore CS0169", generated);
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void Converter_DirectiveInsideConditional_RemainsConditionalAndIsNotDuplicated()
    {
        const string csharp = """
            #if FEATURE
            #error feature-only
            #endif
            public class DirectiveHost { }
            """;

        var result = new CSharpToCalorConverter().Convert(csharp, "ConditionalDirective.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Equal(1, result.CalorSource!.Split("#error feature-only").Length - 1);
        var generated = CompileCalorToCSharp(result.CalorSource);
        Assert.Equal(1, generated.Split("#error feature-only").Length - 1);
        Assert.True(
            generated.IndexOf("#if FEATURE", StringComparison.Ordinal)
            < generated.IndexOf("#error feature-only", StringComparison.Ordinal));
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "conditional-directive.g.cs")],
            new GeneratedCSharpCompilationContext());
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Theory]
    [InlineData(
        """
        public class DirectiveHost
        {
        #if FEATURE
        #error member-feature-only
        #endif
            public int Value;
        }
        """,
        "#error member-feature-only")]
    [InlineData(
        """
        public class DirectiveHost
        {
            public void Run()
            {
        #if FEATURE
        #error statement-feature-only
        #endif
            }
        }
        """,
        "#error statement-feature-only")]
    public void Converter_DirectiveInsideMemberOrStatementConditional_DoesNotEscape(
        string csharp,
        string directive)
    {
        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "ScopedConditionalDirective.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        var directiveIndex = generated.IndexOf(directive, StringComparison.Ordinal);
        var ifIndex = generated.LastIndexOf(
            "#if FEATURE",
            directiveIndex,
            StringComparison.Ordinal);
        var endIndex = generated.IndexOf(
            "#endif",
            directiveIndex,
            StringComparison.Ordinal);
        Assert.True(ifIndex >= 0 && ifIndex < directiveIndex);
        Assert.True(directiveIndex < endIndex);
        Assert.Equal(1, generated.Split(directive).Length - 1);
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "scoped-directive.g.cs")],
            new GeneratedCSharpCompilationContext());
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void Converter_ConditionalMembersAndDeclarations_RetainSourceOrder()
    {
        const string csharp = """
            public class Before { public static int Value = 0; }
            #if FEATURE
            public class Conditional { public static int Value = 1; }
            #endif
            public class After { public static int Value = 2; }

            public class FieldOrder
            {
                public static int BeforeField = 0;
            #if FEATURE
                public static int ConditionalField = 1;
            #endif
                public static int AfterField = 2;
            }
            """;

        var result = new CSharpToCalorConverter().Convert(csharp, "Order.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);

        Assert.True(
            generated.IndexOf("class Before", StringComparison.Ordinal)
            < generated.IndexOf("#if FEATURE", StringComparison.Ordinal));
        Assert.True(
            generated.IndexOf("#if FEATURE", StringComparison.Ordinal)
            < generated.IndexOf("class After", StringComparison.Ordinal));
        Assert.True(
            generated.IndexOf("BeforeField", StringComparison.Ordinal)
            < generated.IndexOf("ConditionalField", StringComparison.Ordinal));
        Assert.True(
            generated.IndexOf("ConditionalField", StringComparison.Ordinal)
            < generated.IndexOf("AfterField", StringComparison.Ordinal));
    }

    [Fact]
    public void ConversionOptions_RetainsDeprecatedStripPreprocessorCompatibilityProperty()
    {
        Assert.NotNull(typeof(ConversionOptions).GetProperty("StripPreprocessor"));
    }

    [Fact]
    public void ConversionOptions_LegacyStripPreprocessor_RemainsAcceptedAndUsesRoslyn()
    {
#pragma warning disable CS0618
        var options = new ConversionOptions { StripPreprocessor = true };
#pragma warning restore CS0618
        var result = new CSharpToCalorConverter(options).Convert(
            "#if false\npublic class Dead { }\n#else\npublic class Live { }\n#endif");

        Assert.Equal(ConversionFidelity.Lossy, options.Fidelity);
        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains("Live", result.CalorSource);
        Assert.DoesNotContain("Dead", result.CalorSource);
    }

    [Fact]
    public void Converter_ConditionalDefine_UsesWholeUnitWithoutGeneratedTokens()
    {
        const string csharp = """
            #if FEATURE
            #define INNER
            #endif
            #if INNER
            public class InnerEnabled { }
            #else
            public class InnerDisabled { }
            #endif
            """;

        var result = new CSharpToCalorConverter().Convert(csharp, "Define.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);

        Assert.StartsWith("#if FEATURE", generated);
        Assert.DoesNotContain("// <auto-generated>", generated);
        Assert.Contains("#define INNER", generated);
        var enabled = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "define-enabled.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["FEATURE"]
            });
        var disabled = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "define-disabled.g.cs")],
            new GeneratedCSharpCompilationContext());
        Assert.True(enabled.CompilationSuccess, string.Join("\n", enabled.FormattedCompilationErrors));
        Assert.True(disabled.CompilationSuccess, string.Join("\n", disabled.FormattedCompilationErrors));
    }

    [Theory]
    [InlineData("#nullable disable", false)]
    [InlineData("#warning preserved-warning", false)]
    [InlineData("#pragma warning disable CS0168", false)]
    [InlineData("#pragma checksum \"file.cs\" \"{406EA660-64CF-4C82-B6F0-42D48172A799}\" \"0123456789abcdef\"", false)]
    [InlineData("#line 200 \"mapped.cs\"", true)]
    public void Converter_NonconditionalDirective_IsPreservedVerbatim(
        string directive,
        bool requiresInterop)
    {
        var result = new CSharpToCalorConverter().Convert(
            $"{directive}\npublic class DirectiveHost {{ }}",
            "Directive.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(directive, CompileCalorToCSharp(result.CalorSource!));
        if (requiresInterop)
        {
            Assert.Contains(
                result.Losses,
                loss => loss.Kind == ConversionLossKind.InteropPreserved);
        }
        else
        {
            Assert.Contains(
                result.Ast!.Items,
                item => item is CompilerDirectiveNode node
                    && node.Code == directive);
            Assert.DoesNotContain(
                result.Losses,
                loss => loss.Kind == ConversionLossKind.InteropPreserved);
            Assert.Contains("raw directive:", result.CalorSource);
        }
    }

    [Fact]
    public void Converter_ErrorDirective_IsPreservedEvenThoughCompilationFails()
    {
        const string directive = "#error preserved-error";
        var result = new CSharpToCalorConverter().Convert(
            $"{directive}\npublic class DirectiveHost {{ }}",
            "ErrorDirective.cs");

        Assert.False(result.Success);
        Assert.Contains("raw directive:error-directive", result.CalorSource);
        Assert.Contains(
            result.Ast!.Items,
            item => item is CompilerDirectiveNode node
                && node.Code == directive);
        Assert.DoesNotContain(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved);
        Assert.Contains(
            result.Issues,
            issue => issue.Feature == "active-error-directive");
    }

    [Fact]
    public void CompilerDirectiveNode_RoundTripsExactMemberPositionWithoutInteropLoss()
    {
        const string csharp = """
            public class DirectiveOrder
            {
                public int Before() => 1;
            #pragma warning disable CS0168
                public int After() => 2;
            #pragma warning restore CS0168
            }
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "DirectiveOrder.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.DoesNotContain(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        var before = generated.IndexOf("Before()", StringComparison.Ordinal);
        var disable = generated.IndexOf(
            "#pragma warning disable CS0168",
            StringComparison.Ordinal);
        var after = generated.IndexOf("After()", StringComparison.Ordinal);
        var restore = generated.IndexOf(
            "#pragma warning restore CS0168",
            StringComparison.Ordinal);
        Assert.True(
            before < disable && disable < after && after < restore,
            generated);
        Assert.True(
            GeneratedCSharpCompiler.Validate(generated)
                .CompilationSuccess);
    }

    [Fact]
    public void CompilationUnitUsingsAndDirectives_RoundTripInExactSourceOrder()
    {
        const string csharp = """
            global using TextAlias = System.Text;
            #nullable disable
            using System;
            #pragma warning disable CS0618
            using LegacyAlias = Demo.Legacy;
            #pragma warning restore CS0618
            #nullable restore

            namespace Demo
            {
                [Obsolete("legacy")]
                public class Legacy { }

                public class Host
                {
                    public TextAlias.StringBuilder Create() => new();
                }
            }
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "CompilationUnitDirectiveOrder.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.DoesNotContain(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        var globalUsing = generated.IndexOf(
            "global using TextAlias = System.Text;",
            StringComparison.Ordinal);
        var nullableDisable = generated.IndexOf(
            "#nullable disable",
            StringComparison.Ordinal);
        var systemUsing = generated.IndexOf(
            "using System;",
            StringComparison.Ordinal);
        var pragmaDisable = generated.IndexOf(
            "#pragma warning disable CS0618",
            StringComparison.Ordinal);
        var aliasUsing = generated.IndexOf(
            "using LegacyAlias = Demo.Legacy;",
            StringComparison.Ordinal);
        var pragmaRestore = generated.IndexOf(
            "#pragma warning restore CS0618",
            StringComparison.Ordinal);
        var nullableRestore = generated.IndexOf(
            "#nullable restore",
            StringComparison.Ordinal);
        var declaration = generated.IndexOf(
            "class Legacy",
            StringComparison.Ordinal);
        Assert.True(
            globalUsing < nullableDisable
            && nullableDisable < systemUsing
            && systemUsing < pragmaDisable
            && pragmaDisable < aliasUsing
            && aliasUsing < pragmaRestore
            && pragmaRestore < nullableRestore
            && nullableRestore < declaration,
            generated);
        Assert.Equal(
            1,
            generated.Split(
                "#pragma warning disable CS0618",
                StringSplitOptions.None).Length - 1);
        Assert.Equal(
            1,
            generated.Split(
                "#pragma warning restore CS0618",
                StringSplitOptions.None).Length - 1);
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "CompilationUnitDirectiveOrder.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                TreatWarningsAsErrors = true
            });
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void GlobalUsing_SatisfiesGeneratedNamespaceDependencyWithoutDuplicate()
    {
        const string csharp = """
            global using System;

            public class GlobalImportHost
            {
                public DateTime Value { get; }
            }
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "GlobalImport.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.DoesNotContain(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            1,
            generated.Split(
                "using System;",
                StringSplitOptions.None).Length - 1);
        Assert.Contains("global using System;", generated);
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "GlobalImport.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                TreatWarningsAsErrors = true
            });
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void InvalidLateGlobalUsing_IsNotSilentlyReorderedAsZeroLoss()
    {
        const string csharp = """
            using System;
            global using System.Text;

            public class InvalidGlobalUsingOrder { }
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "InvalidGlobalUsingOrder.cs");

        Assert.False(result.Success);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.True(
            generated.IndexOf(
                "using System;",
                StringComparison.Ordinal)
            < generated.IndexOf(
                "global using System.Text;",
                StringComparison.Ordinal),
            generated);
        var validation = GeneratedCSharpCompiler.Validate(generated);
        Assert.False(validation.CompilationSuccess);
        Assert.Contains(
            validation.CompilationErrors,
            diagnostic => diagnostic.Id == "CS8915");
    }

    [Fact]
    public void UsingAfterConditionalDeclaration_UsesWholeUnitPassthrough()
    {
        const string csharp = """
            #if FEATURE
            public class BeforeUsing { }
            #endif
            global using System;
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "ConditionalLateUsing.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved
                && loss.Feature
                    == "compilation-unit-using-ordering");
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            csharp.Replace("\r\n", "\n", StringComparison.Ordinal),
            generated.Replace("\r\n", "\n", StringComparison.Ordinal));
        var invalid = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "ConditionalLateUsing.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["FEATURE"]
            });
        Assert.False(invalid.CompilationSuccess);
        Assert.Contains(
            invalid.CompilationErrors,
            diagnostic => diagnostic.Id == "CS8915"
                || diagnostic.Id == "CS1529");
    }

    [Fact]
    public void NestedConditionalDeclarationBeforeConditionalUsing_PreservesAllConfigurations()
    {
        const string csharp = """
            #if OUTER
            #if INNER
            public class NestedBeforeUsing { }
            #endif
            #if USE_IMPORT
            using System;
            #endif
            #endif
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "NestedConditionalLateUsing.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved
                && loss.Feature
                    == "compilation-unit-using-ordering");
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            csharp.Replace("\r\n", "\n", StringComparison.Ordinal),
            generated.Replace("\r\n", "\n", StringComparison.Ordinal));

        var valid = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "NestedConditionalLateUsing.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["OUTER", "USE_IMPORT"]
            });
        Assert.True(
            valid.CompilationSuccess,
            string.Join("\n", valid.FormattedCompilationErrors));

        var invalid = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "NestedConditionalLateUsing.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols =
                    ["OUTER", "INNER", "USE_IMPORT"]
            });
        Assert.False(invalid.CompilationSuccess);
        Assert.Contains(
            invalid.CompilationErrors,
            diagnostic => diagnostic.Id == "CS1529");
    }

    [Fact]
    public void ManyConditionalSymbols_CannotHideLateUsingConfiguration()
    {
        const string csharp = """
            #if A
            public class BeforeManySymbolUsing { }
            #endif
            #if A
            using
            System;
            #endif
            #if B || C || D || E || F || G || H || I
            #warning unrelated-symbols
            #endif
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "ManySymbolLateUsing.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved
                && loss.Feature
                    == "compilation-unit-using-ordering");
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            csharp.Replace("\r\n", "\n", StringComparison.Ordinal),
            generated.Replace("\r\n", "\n", StringComparison.Ordinal));
        var invalid = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "ManySymbolLateUsing.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["A"]
            });
        Assert.False(invalid.CompilationSuccess);
        Assert.Contains(
            invalid.CompilationErrors,
            diagnostic => diagnostic.Id == "CS1529");
    }

    [Fact]
    public void ConditionalUsing_GeneratesDependencyOnlyForUncoveredConfigurations()
    {
        const string csharp = """
            #if FEATURE
            using System;
            #endif

            public class ConditionalImportHost
            {
                public System.DateTime Value { get; }
            }
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "ConditionalImport.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.DoesNotContain(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            2,
            generated.Split(
                "using System;",
                StringSplitOptions.None).Length - 1);
        Assert.Contains("#if !(", generated);
        foreach (var symbols in new[]
                 {
                     Array.Empty<string>(),
                     new[] { "FEATURE" }
                 })
        {
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(
                    generated,
                    "ConditionalImport.g.cs")],
                new GeneratedCSharpCompilationContext
                {
                    PreprocessorSymbols = symbols,
                    TreatWarningsAsErrors = true
                });
            Assert.True(
                validation.CompilationSuccess,
                string.Join("\n", validation.FormattedCompilationErrors));
        }
    }

    [Fact]
    public void ConditionalInteropUsing_GeneratesDependencyOnlyForUncoveredConfigurations()
    {
        const string csharp = """
            #if FEATURE
            using System;
            namespace ConditionalInterop
            {
                public class PreservedNamespace { }
            }
            #endif

            public class ConditionalInteropImportHost
            {
                public System.DateTime Value { get; }
            }
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "ConditionalInteropImport.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved
                && loss.Feature
                    == "preprocessor-unparsed-remainder");
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            2,
            generated.Split(
                "using System;",
                StringSplitOptions.None).Length - 1);
        Assert.Contains("#if !(", generated);
        foreach (var symbols in new[]
                 {
                     Array.Empty<string>(),
                     new[] { "FEATURE" }
                 })
        {
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(
                    generated,
                    "ConditionalInteropImport.g.cs")],
                new GeneratedCSharpCompilationContext
                {
                    PreprocessorSymbols = symbols,
                    TreatWarningsAsErrors = true
                });
            Assert.True(
                validation.CompilationSuccess,
                string.Join("\n", validation.FormattedCompilationErrors));
        }
    }

    [Fact]
    public void NestedConditionalDeclaration_DoesNotHoistFollowingNullableDirective()
    {
        const string csharp = """
            #nullable enable
            #if OUTER
            #if INNER
            public class BeforeNullableDisable
            {
                public string Value = null;
            }
            #endif
            #endif
            #nullable disable
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "NestedConditionalNullable.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.True(
            generated.IndexOf(
                "class BeforeNullableDisable",
                StringComparison.Ordinal)
            < generated.LastIndexOf(
                "#nullable disable",
                StringComparison.Ordinal),
            generated);
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "NestedConditionalNullable.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["OUTER", "INNER"],
                TreatWarningsAsErrors = true
            });
        Assert.False(validation.CompilationSuccess);
        Assert.Contains(
            validation.CompilationErrors,
            diagnostic => diagnostic.Id == "CS8625");
    }

    [Fact]
    public void CompilerDirectivesInterleavedWithTopLevelStatements_UseWholeUnitPassthrough()
    {
        const string csharp = """
            using System;
            Console.WriteLine("before");
            #nullable disable
            #pragma warning disable CS0168
            try
            {
            }
            catch (Exception unused)
            {
                Console.WriteLine("caught");
            }
            #pragma warning restore CS0168
            Console.WriteLine("after");
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "TopLevelDirectiveOrder.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved
                && loss.Feature == "top-level-directive-ordering");
        Assert.Contains(
            result.Ast!.InteropBlocks,
            interop => interop.IsCompilationUnitPassthrough);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            csharp.Replace("\r\n", "\n", StringComparison.Ordinal),
            generated.Replace("\r\n", "\n", StringComparison.Ordinal));
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "TopLevelDirectiveOrder.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                OutputKind = OutputKind.ConsoleApplication,
                TreatWarningsAsErrors = true
            });
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void CompilerDirectivesSurroundingTopLevelStatements_UseWholeUnitPassthrough()
    {
        const string csharp = """
            #pragma warning disable CS0618
            _ = new Legacy();
            _ = new Legacy();
            #pragma warning restore CS0618

            [System.Obsolete("legacy")]
            public sealed class Legacy { }
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "TopLevelDirectiveScope.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved
                && loss.Feature == "top-level-directive-ordering");
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            csharp.Replace("\r\n", "\n", StringComparison.Ordinal),
            generated.Replace("\r\n", "\n", StringComparison.Ordinal));
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "TopLevelDirectiveScope.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                OutputKind = OutputKind.ConsoleApplication,
                TreatWarningsAsErrors = true
            });
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void CompilerDirectiveNode_ConditionalDirectiveOnlyBranch_IsNotDropped()
    {
        const string csharp = """
            public class DirectiveHost { }
            #if FEATURE
            #warning MUST_SURVIVE
            #else
            #pragma warning disable CS0168
            #endif
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "ConditionalDirectiveOnly.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.DoesNotContain(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Contains("#if FEATURE", generated);
        Assert.Contains("#warning MUST_SURVIVE", generated);
        Assert.Contains("#else", generated);
        Assert.Contains("#pragma warning disable CS0168", generated);
        Assert.Contains("#endif", generated);
    }

    [Fact]
    public void ConditionalPreambleDirective_IsNotEmittedTwice()
    {
        const string csharp = """
            #if FEATURE
            #pragma warning disable CS0169
            public class ConditionalWarning
            {
                private int _unused;
            }
            #pragma warning restore CS0169
            #endif
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "ConditionalPreambleDirective.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.DoesNotContain(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.True(
            generated.Split(
                "#pragma warning disable CS0169",
                StringSplitOptions.None).Length - 1 == 1,
            generated);
        Assert.Equal(
            1,
            generated.Split(
                "#pragma warning restore CS0169",
                StringSplitOptions.None).Length - 1);
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "ConditionalPreambleDirective.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["FEATURE"],
                TreatWarningsAsErrors = true
            });
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void CompilerDirectiveInsideSwitchSection_PreservesOwningStatementAsInterop()
    {
        const string csharp = """
            public static class SwitchDirective
            {
                [System.Obsolete("old")]
                private static void Old() { }

                public static int Read(int value)
                {
                    switch (value)
                    {
                        case 0:
            #pragma warning disable CS0618
                            Old();
            #pragma warning restore CS0618
                            return 1;
                        default:
                            return 2;
                    }
                }
            }
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "SwitchDirective.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved
                && loss.Feature == "compiler-directive-placement");
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            1,
            generated.Split(
                "#pragma warning disable CS0618",
                StringSplitOptions.None).Length - 1);
        Assert.Equal(
            1,
            generated.Split(
                "#pragma warning restore CS0618",
                StringSplitOptions.None).Length - 1);
        var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(
                    generated,
                    "SwitchDirective.g.cs")],
                new GeneratedCSharpCompilationContext
                {
                    TreatWarningsAsErrors = true
                });
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void CompilerDirectiveInsideEnum_PreservesOwningTypeAsInterop()
    {
        const string csharp = """
            public enum DirectiveEnum
            {
                Before,
            #pragma warning disable CS1591
                After
            #pragma warning restore CS1591
            }
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "DirectiveEnum.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Contains("#pragma warning disable CS1591", generated);
        Assert.Contains("#pragma warning restore CS1591", generated);
        Assert.Contains("enum DirectiveEnum", generated);
    }

    [Fact]
    public void CompilerDirectivesInConditionalNestedScopes_PreserveWholeDeclarations()
    {
        const string csharp = """
            #if FEATURE
            public static class ConditionalSwitchDirective
            {
                [System.Obsolete("old")]
                private static void Old() { }

                public static int Read(int value)
                {
                    switch (value)
                    {
                        case 0:
            #pragma warning disable CS0618
                            Old();
            #pragma warning restore CS0618
                            return 1;
                        default:
                            return 2;
                    }
                }
            }

            public enum ConditionalDirectiveEnum
            {
                Before,
            #pragma warning disable CS1591
                After
            #pragma warning restore CS1591
            }
            #endif
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "ConditionalNestedDirectives.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Equal(
            2,
            result.Losses.Count(loss =>
                loss.Kind == ConversionLossKind.InteropPreserved
                && loss.Feature == "compiler-directive-placement"));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            1,
            generated.Split(
                "class ConditionalSwitchDirective",
                StringSplitOptions.None).Length - 1);
        Assert.Equal(
            1,
            generated.Split(
                "enum ConditionalDirectiveEnum",
                StringSplitOptions.None).Length - 1);
        Assert.Equal(
            1,
            generated.Split(
                "#pragma warning disable CS0618",
                StringSplitOptions.None).Length - 1);
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "ConditionalNestedDirectives.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["FEATURE"],
                TreatWarningsAsErrors = true
            });
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void CompilerDirectiveInConditionalDeclarationHeader_DoesNotDuplicateType()
    {
        const string csharp = """
            #if FEATURE
            [System.Obsolete]
            #pragma warning disable CS0618
            public class HeaderDirective { }
            #pragma warning restore CS0618
            #endif
            """;

        var result = new CSharpToCalorConverter()
            .Convert(csharp, "ConditionalHeaderDirective.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved
                && loss.Feature == "compiler-directive-placement");
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            1,
            generated.Split(
                "class HeaderDirective",
                StringSplitOptions.None).Length - 1);
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(
                generated,
                "ConditionalHeaderDirective.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["FEATURE"]
            });
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public async Task ProjectMigration_UsesMsBuildConfigurationSymbolsAndRecordsMetadata()
    {
        var debug = await MigrateConfigurationAsync("Debug", "DEBUG_BRANCH");
        var release = await MigrateConfigurationAsync("Release", "RELEASE_BRANCH");

        AssertPreprocessorBlock(debug.Calor, "DEBUG_BRANCH");
        AssertPreprocessorBlock(release.Calor, "DEBUG_BRANCH");
        Assert.Contains("DEBUG_BRANCH", debug.Metadata.DefinedSymbols);
        Assert.Contains("RELEASE_BRANCH", release.Metadata.DefinedSymbols);
        Assert.Equal("Debug", debug.Metadata.Configuration);
        Assert.Equal("Release", release.Metadata.Configuration);

        static async Task<(string Calor, ConversionMetadata Metadata)> MigrateConfigurationAsync(
            string configuration,
            string expectedSymbol)
        {
            var directory = Path.Combine(
                AppContext.BaseDirectory,
                $"issue772-project-{configuration}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var projectPath = Path.Combine(directory, "Conditional.csproj");
            var sourcePath = Path.Combine(directory, "Conditional.cs");
            var outputPath = Path.ChangeExtension(sourcePath, ".calr");
            await File.WriteAllTextAsync(
                projectPath,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <DefineConstants Condition="'$(Configuration)' == 'Debug'">$(DefineConstants);DEBUG_BRANCH</DefineConstants>
                    <DefineConstants Condition="'$(Configuration)' == 'Release'">$(DefineConstants);RELEASE_BRANCH</DefineConstants>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(
                sourcePath,
                """
                #if DEBUG_BRANCH
                public class ConditionalApi { public int Value() => 1; }
                #elif RELEASE_BRANCH
                public class ConditionalApi { public int Value() => 2; }
                #else
                public class ConditionalApi { public int Value() => 3; }
                #endif
                """);
            await RestoreAsync(projectPath);

            var plan = new MigrationPlan
            {
                ProjectPath = directory,
                ProjectFilePath = projectPath,
                Direction = MigrationDirection.CSharpToCalor,
                Entries =
                [
                    new MigrationPlanEntry
                    {
                        SourcePath = sourcePath,
                        OutputPath = outputPath,
                        Convertibility = FileConvertibility.Full,
                        FileSizeBytes = new FileInfo(sourcePath).Length
                    }
                ]
            };

            try
            {
                var report = await new ProjectMigrator(new MigrationPlanOptions
                {
                    Configuration = configuration,
                    Parallel = false,
                    MergePartialClasses = false
                }).ExecuteAsync(plan);
                var file = Assert.Single(report.FileResults);
                Assert.True(
                    file.Status is FileMigrationStatus.Success or FileMigrationStatus.Partial,
                    string.Join(Environment.NewLine, file.Issues));
                Assert.Contains(expectedSymbol, file.Metadata!.DefinedSymbols);
                return (await File.ReadAllTextAsync(outputPath), file.Metadata);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        static async Task RestoreAsync(string projectPath)
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("restore");
            startInfo.ArgumentList.Add(projectPath);
            startInfo.ArgumentList.Add("--ignore-failed-sources");
            using var process = System.Diagnostics.Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(
                process.ExitCode == 0,
                $"{await output}{Environment.NewLine}{await error}");
        }
    }

    [Fact]
    public void PartialClassMerger_KeepsMergedClassInsideDirectiveScope()
    {
        var first = new CSharpToCalorConverter().Convert(
            """
            #pragma warning disable CS0169
            namespace Demo;
            public partial class PartialType { private int _first; }
            #pragma warning restore CS0169
            """,
            "First.cs");
        var second = new CSharpToCalorConverter().Convert(
            """
            namespace Demo;
            public partial class PartialType { private int _second; }
            """,
            "Second.cs");
        Assert.True(first.Success, GetErrorMessage(first));
        Assert.True(second.Success, GetErrorMessage(second));

        var merged = new PartialClassMerger().Merge([first.Ast!, second.Ast!]);
        var target = merged[0];
        var disableIndex = target.Items.ToList().FindIndex(item =>
            item is CompilerDirectiveNode directive
            && directive.Code.Contains("disable CS0169", StringComparison.Ordinal));
        var classIndex = target.Items.ToList().FindIndex(item =>
            item is ClassDefinitionNode);
        var restoreIndex = target.Items.ToList().FindIndex(item =>
            item is CompilerDirectiveNode directive
            && directive.Code.Contains("restore CS0169", StringComparison.Ordinal));

        Assert.True(disableIndex >= 0 && disableIndex < classIndex);
        Assert.True(classIndex < restoreIndex);
        Assert.Equal(2, Assert.Single(target.Classes).Fields.Count);
    }

    [Theory]
    [InlineData(
        """
        public class ConditionalExpression
        {
            private static int Choose(int value) => value;
            public int Value() => Choose(
        #if FEATURE
                1
        #else
                2
        #endif
            );
        }
        """)]
    [InlineData(
        """
        public class ConditionalAccessor
        {
            public int Value
            {
        #if FEATURE
                get => 1;
        #else
                get => 2;
        #endif
            }
        }
        """)]
    [InlineData(
        """
        using System;
        public class ConditionalLambda
        {
            public int Value()
            {
                Func<int> get = () =>
                {
        #if FEATURE
                    return 1;
        #else
                    return 2;
        #endif
                };
                return get();
            }
        }
        """)]
    [InlineData(
        """
        public class ConditionalInitializer
        {
            public int Value()
            {
                int value =
        #if FEATURE
                    1
        #else
                    2
        #endif
                    ;
                return value;
            }
        }
        """)]
    [InlineData(
        """
        public class ConditionalSwitchArm
        {
            public int Value(int input)
            {
                return input switch
                {
        #if FEATURE
                    1 => 10,
        #else
                    1 => 20,
        #endif
                    _ => 0
                };
            }
        }
        """)]
    [InlineData(
        """
        using System.Linq;
        public class ConditionalQuery
        {
            public int[] Value(int[] values)
            {
                var query =
                    from value in values
        #if FEATURE
                    where value > 0
        #else
                    where value < 0
        #endif
                    select value;
                return query.ToArray();
            }
        }
        """)]
    [InlineData(
        """
        public class ConditionalInterpolation
        {
            public string Value()
            {
                string value =
        #if FEATURE
                    $"{1}"
        #else
                    $"{2}"
        #endif
                    ;
                return value;
            }
        }
        """)]
    public void Converter_UnmodeledConditionalPlacement_PreservesWholeMember(
        string csharp)
    {
        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "UnmodeledConditional.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains("#if FEATURE", result.CalorSource);
        Assert.Contains("#else", result.CalorSource);
        Assert.Contains(
            result.Losses,
            loss => loss.Kind == ConversionLossKind.InteropPreserved
                && (loss.Feature is "conditional-unmodeled-placement"
                    or "conditional-expression-fragment"));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        foreach (var symbols in new[] { Array.Empty<string>(), new[] { "FEATURE" } })
        {
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(generated, "unmodeled.g.cs")],
                new GeneratedCSharpCompilationContext
                {
                    PreprocessorSymbols = symbols
                });
            Assert.True(
                validation.CompilationSuccess,
                string.Join("\n", validation.FormattedCompilationErrors));
        }
    }

    [Fact]
    public void Converter_ConditionalTopLevelStatements_PreservesWholeCompilationUnit()
    {
        const string csharp = """
            global using Text = System.Text;
            using System;
            #if FEATURE
            Console.WriteLine("feature");
            #else
            Console.WriteLine("fallback");
            #endif
            """;

        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "TopLevel.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Equal("_global", result.Ast!.Name);
        Assert.Contains("feature", result.CalorSource);
        Assert.Contains("fallback", result.CalorSource);
        Assert.Contains(
            result.Losses,
            loss => loss.Feature == "conditional-top-level-statement");
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.StartsWith(
            "global using Text = System.Text;",
            generated,
            StringComparison.Ordinal);
        Assert.DoesNotContain("// <auto-generated>", generated);
        Assert.DoesNotContain("#nullable enable", generated);
        foreach (var symbols in new[] { Array.Empty<string>(), new[] { "FEATURE" } })
        {
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(generated, "top-level.g.cs")],
                new GeneratedCSharpCompilationContext
                {
                    OutputKind = OutputKind.ConsoleApplication,
                    PreprocessorSymbols = symbols
                });
            Assert.True(
                validation.CompilationSuccess,
                string.Join("\n", validation.FormattedCompilationErrors));
        }
    }

    [Fact]
    public void PreservedConversion_ContainsNoInternalMarkersAndVerifiesNormally()
    {
        const string csharp = """
            #if FEATURE
            public record ConditionalApi(int Value);
            #else
            public sealed class ConditionalApi
            {
                public ConditionalApi(int value) { Value = value; }
                public int Value { get; }
            }
            #endif
            """;

        var conversion = new CSharpToCalorConverter()
            .Convert(csharp, "ConditionalApi.cs");

        Assert.True(conversion.Success, GetErrorMessage(conversion));
        Assert.DoesNotContain("§AP", conversion.CalorSource);
        Assert.DoesNotContain(
            "__CALOR_OPAQUE_BOUNDARY__",
            conversion.CalorSource);
        Assert.Empty(conversion.Losses);
        Assert.True(Assert.Single(Assert.Single(conversion.Ast!.TypePreprocessorBlocks).Classes).IsRecord);
        Assert.Equal(
            SupportLevel.Partial,
            FeatureSupport.GetSupportLevel(
                "conditional-declaration"));
        var compilation = Program.Compile(
            conversion.CalorSource!,
            "ConditionalApi.calr",
            new CompilationOptions
            {
                DeferGeneratedOutputValidation = true,
                EnforceEffects = false
            });
        Assert.False(
            compilation.HasErrors,
            string.Join("\n", compilation.Diagnostics));
        foreach (var symbols in new[] { Array.Empty<string>(), new[] { "FEATURE" } })
        {
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(compilation.GeneratedCode, "conditional-record.g.cs")],
                new GeneratedCSharpCompilationContext { PreprocessorSymbols = symbols });
            Assert.True(validation.CompilationSuccess, string.Join("\n", validation.FormattedCompilationErrors));
        }
    }

    // A type declared in both arms of `#if`/`#else` has two declarations with one name, so the
    // effect pass cannot pick one by name. Inside its own members the name means that type: the
    // record's synthesized constructor stores `this.Value` through its own init accessor (it was
    // charged `unknown`, Calor0422). Outside both arms the name stays ambiguous and is charged
    // `unknown`, even though both getters are pure: the control below.
    [Fact]
    public void SameNameTypesInIfElseArms_ResolveTheirOwnAccessors_OutsideCallersStayUnknown()
    {
        const string arms = """
            module ConditionalApi
              pp FEATURE
                record ConditionalApi (int:Value)

              pp else
                class ConditionalApi sealed
                  property int:Value
                    get public

                  ctor (int:value)
                    set Value value

            """;
        var options = new CompilationOptions { StatusWriter = TextWriter.Null, DeferGeneratedOutputValidation = true };
        var own = Program.Compile(arms, "arms.calr", options);
        Assert.False(own.HasErrors, string.Join("\n", own.Diagnostics));
        Assert.DoesNotContain(own.Diagnostics, diagnostic => diagnostic.Code is "Calor0411" or "Calor0422");

        var outside = Program.Compile(arms + """
              module Use
                func Touch (ConditionalApi:api) → int
                  !
                  return api.Value

            """, "outside.calr", options);
        Assert.Contains(outside.Diagnostics, diagnostic =>
            diagnostic.Code == "Calor0411" && diagnostic.Message.Contains("ConditionalApi.get_Value"));
        Assert.Contains(outside.Diagnostics.Errors, diagnostic =>
            diagnostic.Code == "Calor0410" && diagnostic.Message.Contains("'Touch'"));
    }

    [Fact]
    public void Converter_NestedMalformedInactiveBranch_PreservesOriginalRemainder()
    {
        const string csharp = """
            #if ACTIVE
            public class Good { public int Value() => 1; }
            #else
            public class Broken { this is deliberately malformed
            #if INNER
            still malformed inner content
            #else
            other malformed inner content
            #endif
            }
            #endif
            """;

        var result = new CSharpToCalorConverter(new ConversionOptions
        {
            DefinedSymbols = ["ACTIVE"]
        }).Convert(csharp, "MalformedInactive.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains("this is deliberately malformed", result.CalorSource);
        Assert.Contains("#if INNER", result.CalorSource);
        Assert.Contains("other malformed inner content", result.CalorSource);
        Assert.Contains(
            result.Losses,
            loss => loss.Feature is "preprocessor-ownership-fallback"
                or "preprocessor-unparsed-remainder");
        var generated = CompileCalorToCSharp(result.CalorSource!);
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "malformed-inactive.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["ACTIVE"]
            });
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void Converter_NestedInactiveConditional_RetainsEnclosingDeclarationOwnership()
    {
        const string csharp = """
            #if ACTIVE
            public class Good { }
            #else
            public class Owner
            {
            #if INNER
                public int InnerValue;
            #else
                public int FallbackValue;
            #endif
            }
            #endif
            """;

        var result = new CSharpToCalorConverter(new ConversionOptions
        {
            DefinedSymbols = ["ACTIVE"]
        }).Convert(csharp, "NestedOwnership.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var outer = Assert.Single(result.Ast!.TypePreprocessorBlocks);
        var inactive = outer.ElseBranch!;
        Assert.Empty(inactive.NestedBlocks);
        var owner = Assert.Single(inactive.Classes);
        Assert.Equal("Owner", owner.Name);
        Assert.Single(owner.PreprocessorBlocks);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Contains("class Owner", generated);
        Assert.Contains("#if INNER", generated);
        var validation = GeneratedCSharpCompiler.Validate(
            [new GeneratedCSharpSource(generated, "owner.g.cs")],
            new GeneratedCSharpCompilationContext
            {
                PreprocessorSymbols = ["ACTIVE"]
            });
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void Converter_MalformedInactiveStatementBranch_IsNeverReparsedOrDropped()
    {
        const string csharp = """
            public class StatementHost
            {
                public int Value()
                {
            #if true
                    return 1;
            #else
                    deliberately malformed statement ???
            #if INNER
                    more malformed content
            #endif
            #endif
                }
            }
            """;

        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "MalformedStatement.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains("deliberately malformed statement", result.CalorSource);
        Assert.Contains("#if INNER", result.CalorSource);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        var validation = GeneratedCSharpCompiler.Validate(generated);
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void Converter_SymbolDirectivesAndConditionals_RetainLexicalOrder()
    {
        const string csharp = """
            #define FIRST
            #if FIRST
            #undef FIRST
            #define SECOND
            #endif
            #if SECOND
            public class Selected { }
            #endif
            """;

        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "SymbolOrder.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);

        var defineFirst = generated.IndexOf("#define FIRST", StringComparison.Ordinal);
        var firstIf = generated.IndexOf("#if FIRST", StringComparison.Ordinal);
        var undefFirst = generated.IndexOf("#undef FIRST", StringComparison.Ordinal);
        var defineSecond = generated.IndexOf("#define SECOND", StringComparison.Ordinal);
        var secondIf = generated.IndexOf("#if SECOND", StringComparison.Ordinal);
        Assert.True(defineFirst < firstIf);
        Assert.True(firstIf < undefFirst);
        Assert.True(undefFirst < defineSecond);
        Assert.True(defineSecond < secondIf);
    }

    [Fact]
    public void Converter_InactiveErrorBeforeLaterDefine_RetainsCompletePreambleOrder()
    {
        const string csharp = """
            #if NEVER
            #error inactive-error
            #endif
            #define LATER
            #if LATER
            public class LaterSelected { }
            #endif
            """;

        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "PreambleOrder.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        var firstIf = generated.IndexOf("#if NEVER", StringComparison.Ordinal);
        var error = generated.IndexOf("#error inactive-error", StringComparison.Ordinal);
        var firstEnd = generated.IndexOf("#endif", error, StringComparison.Ordinal);
        var define = generated.IndexOf("#define LATER", StringComparison.Ordinal);
        Assert.True(firstIf >= 0 && firstIf < error);
        Assert.True(error < firstEnd);
        Assert.True(firstEnd < define);
        var validation = GeneratedCSharpCompiler.Validate(generated);
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void Converter_ConditionalDefine_UsesWholeUnitPassthrough()
    {
        const string csharp = """
            #if FEATURE
            public class FeatureType { }
            #else
            #define FALLBACK
            #endif
            #if FALLBACK
            public class FallbackType { }
            #endif
            """;
        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "ConditionalDefine.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.StartsWith("#if FEATURE", generated);
        Assert.DoesNotContain("// <auto-generated>", generated);
        Assert.Contains("#define FALLBACK", generated);
        var validation = GeneratedCSharpCompiler.Validate(generated);
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void Converter_SharedSuffixConditionalStatement_PreservesWholeMember()
    {
        const string csharp = """
            public class SharedSuffix
            {
                public int Value()
                {
            #if FEATURE
                    return 1
            #else
                    return 2
            #endif
                    ;
                }
            }
            """;
        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "SharedSuffix.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains("raw ", result.CalorSource);
        Assert.Contains("return 1", result.CalorSource);
        Assert.Contains("return 2", result.CalorSource);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        foreach (var symbols in new[] { Array.Empty<string>(), new[] { "FEATURE" } })
        {
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(generated, "shared-suffix.g.cs")],
                new GeneratedCSharpCompilationContext
                {
                    PreprocessorSymbols = symbols
                });
            Assert.True(
                validation.CompilationSuccess,
                string.Join("\n", validation.FormattedCompilationErrors));
        }
    }

    [Fact]
    public void Converter_AttributeBeforeConditionalInterop_DoesNotEmitDanglingDirective()
    {
        const string csharp = """
            [System.Obsolete]
            #if FEATURE
            public record FeatureRecord(int Value);
            #else
            public record FallbackRecord(int Value);
            #endif
            """;
        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "AttributedConditional.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(
            generated.Split("#if FEATURE").Length - 1,
            generated.Split("#endif").Length - 1);
        foreach (var symbols in new[] { Array.Empty<string>(), new[] { "FEATURE" } })
        {
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(generated, "attributed-conditional.g.cs")],
                new GeneratedCSharpCompilationContext
                {
                    PreprocessorSymbols = symbols
                });
            Assert.True(
                validation.CompilationSuccess,
                string.Join("\n", validation.FormattedCompilationErrors));
        }
    }

    [Fact]
    public void Converter_ConditionalNamespaces_PreserveWrappersAtCompilationUnitScope()
    {
        const string csharp = """
            #if FEATURE
            namespace FeatureNs { public class Selected { public int Value => 1; } }
            #else
            namespace FallbackNs { public class Selected { public int Value => 2; } }
            #endif
            """;

        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "ConditionalNamespace.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Contains(
            "namespace FeatureNs { public class Selected",
            generated);
        Assert.Contains(
            "namespace FallbackNs { public class Selected",
            generated);
        Assert.DoesNotContain(
            "namespace FeatureNs\n{\n    namespace FeatureNs",
            generated);
        foreach (var symbols in new[] { Array.Empty<string>(), new[] { "FEATURE" } })
        {
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(generated, "namespace.g.cs")],
                new GeneratedCSharpCompilationContext
                {
                    PreprocessorSymbols = symbols
                });
            Assert.True(
                validation.CompilationSuccess,
                string.Join("\n", validation.FormattedCompilationErrors));
        }
    }

    [Fact]
    public void PartialClassMerger_CanonicalizesLegacyAndExplicitItems()
    {
        var span = TextSpan.Empty;
        var legacyField = new ClassFieldNode(
            span, "Legacy", "i32", Visibility.Private,
            MethodModifiers.None, null, new AttributeCollection(),
            Array.Empty<CalorAttributeNode>());
        var explicitField = new ClassFieldNode(
            span, "Explicit", "i32", Visibility.Private,
            MethodModifiers.None, null, new AttributeCollection(),
            Array.Empty<CalorAttributeNode>());
        var secondField = new ClassFieldNode(
            span, "Second", "i32", Visibility.Private,
            MethodModifiers.None, null, new AttributeCollection(),
            Array.Empty<CalorAttributeNode>());
        var unrelated = EmptyClass("Unrelated", isPartial: false);
        var firstPartial = EmptyClass(
            "Mixed",
            isPartial: true,
            fields: [legacyField, explicitField],
            items: [explicitField]);
        var secondPartial = EmptyClass(
            "Mixed",
            isPartial: true,
            fields: [secondField]);
        var firstModule = ModuleWithClasses(
            "Demo",
            [unrelated, firstPartial],
            items: [unrelated, firstPartial]);
        var secondModule = ModuleWithClasses("Demo", [secondPartial]);

        var merged = new PartialClassMerger().Merge(
            [firstModule, secondModule]);
        var target = merged[0];
        var mixed = Assert.Single(
            target.Classes,
            cls => cls.Name == "Mixed");

        Assert.Equal(
            ["Explicit", "Legacy", "Second"],
            mixed.Fields.Select(field => field.Name).OrderBy(name => name));
        Assert.Equal(
            3,
            mixed.Items.OfType<ClassFieldNode>()
                .Select(field => field.Name)
                .Distinct()
                .Count());
        Assert.Contains(target.Items, item => ReferenceEquals(item, unrelated));
        Assert.Contains(target.Items, item => ReferenceEquals(item, mixed));

        static ClassDefinitionNode EmptyClass(
            string name,
            bool isPartial,
            IReadOnlyList<ClassFieldNode>? fields = null,
            IReadOnlyList<AstNode>? items = null)
            => new(
                TextSpan.Empty, $"c{name}", name,
                false, false, isPartial, false, null,
                Array.Empty<string>(), Array.Empty<TypeParameterNode>(),
                fields ?? Array.Empty<ClassFieldNode>(),
                Array.Empty<PropertyNode>(),
                Array.Empty<ConstructorNode>(),
                Array.Empty<MethodNode>(),
                Array.Empty<EventDefinitionNode>(),
                Array.Empty<OperatorOverloadNode>(),
                new AttributeCollection(),
                Array.Empty<CalorAttributeNode>(),
                items: items);

        static ModuleNode ModuleWithClasses(
            string name,
            IReadOnlyList<ClassDefinitionNode> classes,
            IReadOnlyList<AstNode>? items = null)
            => new(
                TextSpan.Empty, $"m{name}", name,
                Array.Empty<UsingDirectiveNode>(),
                Array.Empty<InterfaceDefinitionNode>(),
                classes,
                Array.Empty<EnumDefinitionNode>(),
                Array.Empty<EnumExtensionNode>(),
                Array.Empty<DelegateDefinitionNode>(),
                Array.Empty<FunctionNode>(),
                new AttributeCollection(),
                Array.Empty<IssueNode>(),
                Array.Empty<AssumeNode>(),
                Array.Empty<InvariantNode>(),
                Array.Empty<DecisionNode>(),
                null,
                items: items);
    }

    [Fact]
    public void NestedType_RestoresOuterEmitterAndParserContext()
    {
        const string calor = """
            module NestedContext NestedContext
              class Outer
                class Inner
                  field int:Value public
                ctor ()
                field int:Value public
                func Get () → int
                  !
                  return Value
            """;

        var module = ParseCalor(calor);
        var outer = Assert.Single(module.Classes);
        Assert.Single(outer.NestedClasses);
        Assert.Single(outer.Constructors);
        Assert.Single(outer.Methods);
        var generated = new CSharpEmitter().Emit(module);

        Assert.Contains("public Outer()", generated);
        Assert.Contains("int Get()", generated);
        var validation = GeneratedCSharpCompiler.Validate(generated);
        Assert.True(
            validation.CompilationSuccess,
            string.Join("\n", validation.FormattedCompilationErrors));

        static ModuleNode ParseCalor(string source)
        {
            var diagnostics = new DiagnosticBag();
            var parser = new Parser(
                new Lexer(source, diagnostics).TokenizeAllForParser(),
                diagnostics);
            var module = parser.Parse();
            Assert.False(
                diagnostics.HasErrors,
                string.Join("\n", diagnostics.Select(d => d.Message)));
            return module;
        }
    }

    [Fact]
    public void Converter_SelectedMode_RemovesInactiveCompilerDirectivesWithDistinctLosses()
    {
        const string csharp = """
            #if FEATURE
            public class Selected { }
            #else
            #nullable disable
            #pragma warning disable CS0169
            #line 200 "inactive.cs"
            #error inactive-error
            public class Fallback { private int _unused; }
            #endif
            """;

        var result = new CSharpToCalorConverter(new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy,
            PreprocessorMode =
                PreprocessorConversionMode.SelectActiveBranchLossy,
            DefinedSymbols = ["FEATURE"]
        }).Convert(csharp, "SelectedDirectives.cs");

        Assert.True(result.Success, GetErrorMessage(result));
        Assert.DoesNotContain("#nullable", result.CalorSource);
        Assert.DoesNotContain("#pragma", result.CalorSource);
        Assert.DoesNotContain("#line", result.CalorSource);
        Assert.DoesNotContain("#error", result.CalorSource);
        var removed = result.Losses
            .Where(loss => loss.Kind == ConversionLossKind.DirectiveRemoved)
            .ToList();
        Assert.Contains(removed, loss => loss.Feature == "nullable-directive");
        Assert.Contains(removed, loss => loss.Feature == "pragma");
        Assert.Contains(removed, loss => loss.Feature == "line-directive");
        Assert.Contains(removed, loss => loss.Feature == "error-directive");
    }

    [Fact]
    public void Converter_ActiveAndInactiveError_UseEffectiveSymbols()
    {
        const string csharp = """
            #if FEATURE
            #error feature-error
            #endif
            public class ErrorHost { }
            """;

        var inactive = new CSharpToCalorConverter().Convert(
            csharp,
            "InactiveError.cs");
        Assert.True(inactive.Success, GetErrorMessage(inactive));

        var active = new CSharpToCalorConverter(new ConversionOptions
        {
            DefinedSymbols = ["FEATURE"]
        }).Convert(csharp, "ActiveError.cs");
        Assert.False(active.Success);
        Assert.Contains("#error feature-error", active.CalorSource);
        Assert.Contains(
            active.Issues,
            issue => issue.Feature == "active-error-directive");

        var selectedActive = new CSharpToCalorConverter(new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy,
            PreprocessorMode =
                PreprocessorConversionMode.SelectActiveBranchLossy,
            DefinedSymbols = ["FEATURE"]
        }).Convert(csharp, "SelectedActiveError.cs");
        Assert.False(selectedActive.Success);
        Assert.Contains(
            selectedActive.Issues,
            issue => issue.Feature == "active-error-directive");
    }

    [Fact]
    public async Task ProjectSelectedMode_RejectsAmbiguousTfmAndUsesExplicitTfm()
    {
        var directory = Path.Combine(
            AppContext.BaseDirectory,
            $"issue772-multitfm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var projectPath = Path.Combine(directory, "Multi.csproj");
        var sourcePath = Path.Combine(directory, "Conditional.cs");
        var outputPath = Path.ChangeExtension(sourcePath, ".calr");
        await File.WriteAllTextAsync(
            projectPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks Condition="'$(Configuration)' == 'Debug'">net10.0;netstandard2.1</TargetFrameworks>
                <TargetFramework Condition="'$(Configuration)' == 'Release'">net10.0</TargetFramework>
                <DefineConstants Condition="'$(TargetFramework)' == 'net10.0'">$(DefineConstants);NET10</DefineConstants>
                <DefineConstants Condition="'$(TargetFramework)' == 'netstandard2.1'">$(DefineConstants);NETSTANDARD</DefineConstants>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(
            sourcePath,
            """
            #if NET10
            public class Selected { public int Value() => 10; }
            #elif NETSTANDARD
            public class Selected { public int Value() => 21; }
            #else
            public class Selected { public int Value() => 0; }
            #endif
            """);
        await RestoreAsync(projectPath);
        var plan = new MigrationPlan
        {
            ProjectPath = directory,
            ProjectFilePath = projectPath,
            Direction = MigrationDirection.CSharpToCalor,
            Entries =
            [
                new MigrationPlanEntry
                {
                    SourcePath = sourcePath,
                    OutputPath = outputPath,
                    Convertibility = FileConvertibility.Full,
                    FileSizeBytes = new FileInfo(sourcePath).Length
                }
            ]
        };

        try
        {
            var preserveAmbiguous = await new ProjectMigrator(
                new MigrationPlanOptions
                {
                    Parallel = false,
                    MergePartialClasses = false
                }).ExecuteAsync(plan);
            var preserveAmbiguousFile = Assert.Single(
                preserveAmbiguous.FileResults);
            Assert.Equal(
                FileMigrationStatus.Partial,
                preserveAmbiguousFile.Status);
            Assert.Equal("preserved", preserveAmbiguousFile.ConversionPaths!.Outcome);
            Assert.Equal("verified", preserveAmbiguousFile.ConversionPaths.RoundTrip);
            Assert.True(File.Exists(outputPath));
            Assert.Contains(
                preserveAmbiguousFile.Issues,
                issue => issue.Feature == "preprocessor-project-selection"
                    && issue.Message.Contains(
                        "never unioned",
                        StringComparison.OrdinalIgnoreCase));

            var ambiguous = await new ProjectMigrator(new MigrationPlanOptions
            {
                Parallel = false,
                MergePartialClasses = false,
                Fidelity = ConversionFidelity.Lossy,
                PreprocessorMode =
                    PreprocessorConversionMode.SelectActiveBranchLossy
            }).ExecuteAsync(plan);
            var ambiguousFile = Assert.Single(ambiguous.FileResults);
            Assert.Equal(FileMigrationStatus.Failed, ambiguousFile.Status);
            Assert.Contains(
                ambiguousFile.Issues,
                issue => issue.Feature == "preprocessor-project-selection"
                    && issue.Message.Contains("ambiguous", StringComparison.OrdinalIgnoreCase));

            var selected = await new ProjectMigrator(new MigrationPlanOptions
            {
                Parallel = false,
                MergePartialClasses = false,
                Fidelity = ConversionFidelity.Lossy,
                PreprocessorMode =
                    PreprocessorConversionMode.SelectActiveBranchLossy,
                TargetFramework = "net10.0"
            }).ExecuteAsync(plan);
            var selectedFile = Assert.Single(selected.FileResults);
            Assert.True(
                selectedFile.Status is FileMigrationStatus.Success
                    or FileMigrationStatus.Partial,
                string.Join("\n", selectedFile.Issues));
            Assert.Equal("net10.0", selectedFile.Metadata!.TargetFramework);
            Assert.Contains("NET10", selectedFile.Metadata.DefinedSymbols);
            var calor = await File.ReadAllTextAsync(outputPath);
            Assert.Contains("return 10", calor);
            Assert.DoesNotContain(
                new Lexer(calor, new DiagnosticBag()).TokenizeAll(),
                token => token.Kind == TokenKind.Preprocessor);

            // 0.30: a lossless refresh refuses an output whose conversion receipt does not
            // match it (it may hold hand edits). The lossy runs above rewrote the output
            // without updating the first run's receipt, so this run starts from a fresh one.
            foreach (var stale in new[] { outputPath, outputPath + ".conversion.json", outputPath + ".conversion.lock" })
                File.Delete(stale);

            var preserveSelected = await new ProjectMigrator(
                new MigrationPlanOptions
                {
                    Parallel = false,
                    MergePartialClasses = false,
                    TargetFramework = "net10.0"
                }).ExecuteAsync(plan);
            var preserveSelectedFile = Assert.Single(
                preserveSelected.FileResults);
            Assert.True(
                preserveSelectedFile.Status is FileMigrationStatus.Success
                    or FileMigrationStatus.Partial,
                string.Join("\n", preserveSelectedFile.Issues));
            Assert.Equal(
                ["NET10"],
                preserveSelectedFile.Metadata!.DefinedSymbols
                    .Where(symbol => symbol is "NET10" or "NETSTANDARD"));

            var releaseSelected = await new ProjectMigrator(
                new MigrationPlanOptions
                {
                    Parallel = false,
                    MergePartialClasses = false,
                    Fidelity = ConversionFidelity.Lossy,
                    PreprocessorMode =
                        PreprocessorConversionMode.SelectActiveBranchLossy,
                    Configuration = "Release"
                }).ExecuteAsync(plan);
            var releaseFile = Assert.Single(releaseSelected.FileResults);
            Assert.True(
                releaseFile.Status is FileMigrationStatus.Success
                    or FileMigrationStatus.Partial,
                string.Join("\n", releaseFile.Issues));
            Assert.Equal("net10.0", releaseFile.Metadata!.TargetFramework);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static async Task RestoreAsync(string projectPath)
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("restore");
            startInfo.ArgumentList.Add(projectPath);
            startInfo.ArgumentList.Add("--ignore-failed-sources");
            using var process = System.Diagnostics.Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(
                process.ExitCode == 0,
                $"{await output}{Environment.NewLine}{await error}");
        }
    }

    [Fact]
    public async Task ProjectValidation_IncludesCallerDefinedSymbols()
    {
        var directory = Path.Combine(
            AppContext.BaseDirectory,
            $"issue772-project-define-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var projectPath = Path.Combine(directory, "Defined.csproj");
        var sourcePath = Path.Combine(directory, "Defined.cs");
        await File.WriteAllTextAsync(
            projectPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(
            sourcePath,
            """
            #if FEATURE
            public class Selected { }
            #else
            #error feature-required
            #endif
            """);
        await RestoreAsync(projectPath);
        var plan = new MigrationPlan
        {
            ProjectPath = directory,
            ProjectFilePath = projectPath,
            Direction = MigrationDirection.CSharpToCalor,
            Entries =
            [
                new MigrationPlanEntry
                {
                    SourcePath = sourcePath,
                    OutputPath = Path.ChangeExtension(sourcePath, ".calr"),
                    Convertibility = FileConvertibility.Full,
                    FileSizeBytes = new FileInfo(sourcePath).Length
                }
            ]
        };

        try
        {
            var report = await new ProjectMigrator(new MigrationPlanOptions
            {
                Parallel = false,
                MergePartialClasses = false,
                DefinedSymbols = ["FEATURE"]
            }).ExecuteAsync(plan);
            var file = Assert.Single(report.FileResults);
            Assert.True(
                file.Status is FileMigrationStatus.Success
                    or FileMigrationStatus.Partial,
                string.Join("\n", file.Issues));
            Assert.Contains("FEATURE", file.Metadata!.DefinedSymbols);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static async Task RestoreAsync(string projectPath)
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("restore");
            startInfo.ArgumentList.Add(projectPath);
            startInfo.ArgumentList.Add("--ignore-failed-sources");
            using var process = System.Diagnostics.Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(
                process.ExitCode == 0,
                $"{await output}{Environment.NewLine}{await error}");
        }
    }

    [Fact]
    public async Task ProjectValidation_UsesCallerLanguageVersionOverride()
    {
        var directory = Path.Combine(
            AppContext.BaseDirectory,
            $"issue772-project-lang-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var projectPath = Path.Combine(directory, "Language.csproj");
        var sourcePath = Path.Combine(directory, "Language.cs");
        await File.WriteAllTextAsync(
            projectPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <LangVersion>11</LangVersion>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(
            sourcePath,
            """
            public class LanguageFeature
            {
                public int[] Values() => [1, 2, 3];
            }
            """);
        await RestoreAsync(projectPath);
        var plan = new MigrationPlan
        {
            ProjectPath = directory,
            ProjectFilePath = projectPath,
            Direction = MigrationDirection.CSharpToCalor,
            Entries =
            [
                new MigrationPlanEntry
                {
                    SourcePath = sourcePath,
                    OutputPath = Path.ChangeExtension(sourcePath, ".calr"),
                    Convertibility = FileConvertibility.Full,
                    FileSizeBytes = new FileInfo(sourcePath).Length
                }
            ]
        };

        try
        {
            var report = await new ProjectMigrator(new MigrationPlanOptions
            {
                Parallel = false,
                MergePartialClasses = false,
                LanguageVersion = LanguageVersion.CSharp12
            }).ExecuteAsync(plan);
            var file = Assert.Single(report.FileResults);
            Assert.True(
                file.Status is FileMigrationStatus.Success
                    or FileMigrationStatus.Partial,
                string.Join("\n", file.Issues));
            Assert.Equal("CSharp12", file.Metadata!.LanguageVersion);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static async Task RestoreAsync(string projectPath)
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("restore");
            startInfo.ArgumentList.Add(projectPath);
            startInfo.ArgumentList.Add("--ignore-failed-sources");
            using var process = System.Diagnostics.Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(
                process.ExitCode == 0,
                $"{await output}{Environment.NewLine}{await error}");
        }
    }

    [Fact]
    public async Task ProjectValidation_PreservesExternAliasReferenceMetadata()
    {
        var directory = Path.Combine(
            AppContext.BaseDirectory,
            $"issue772-project-alias-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var referencePath = Path.Combine(directory, "External.dll");
        var projectPath = Path.Combine(directory, "Alias.csproj");
        var sourcePath = Path.Combine(directory, "AliasConsumer.cs");
        var referenceCompilation = CSharpCompilation.Create(
            "External",
            [CSharpSyntaxTree.ParseText(
                """
                namespace ExternalLib;
                public sealed class Value { public int Number => 42; }
                """)],
            GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using (var stream = File.Create(referencePath))
        {
            var emit = referenceCompilation.Emit(stream);
            Assert.True(
                emit.Success,
                string.Join("\n", emit.Diagnostics));
        }
        await File.WriteAllTextAsync(
            projectPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <Reference Include="External">
                  <HintPath>External.dll</HintPath>
                  <Aliases>External</Aliases>
                </Reference>
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(
            sourcePath,
            """
            extern alias External;
            public class AliasConsumer
            {
                public External::ExternalLib.Value Create() => new();
            }
            """);
        await RestoreAsync(projectPath);
        var plan = new MigrationPlan
        {
            ProjectPath = directory,
            ProjectFilePath = projectPath,
            Direction = MigrationDirection.CSharpToCalor,
            Entries =
            [
                new MigrationPlanEntry
                {
                    SourcePath = sourcePath,
                    OutputPath = Path.ChangeExtension(sourcePath, ".calr"),
                    Convertibility = FileConvertibility.Full,
                    FileSizeBytes = new FileInfo(sourcePath).Length
                }
            ]
        };

        try
        {
            var report = await new ProjectMigrator(new MigrationPlanOptions
            {
                Parallel = false,
                MergePartialClasses = false
            }).ExecuteAsync(plan);
            var file = Assert.Single(report.FileResults);
            Assert.True(
                file.Status is FileMigrationStatus.Success
                    or FileMigrationStatus.Partial,
                string.Join("\n", file.Issues));
            var calor = await File.ReadAllTextAsync(
                Path.ChangeExtension(sourcePath, ".calr"));
            Assert.Contains("extern alias External;", calor);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static async Task RestoreAsync(string projectPath)
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("restore");
            startInfo.ArgumentList.Add(projectPath);
            startInfo.ArgumentList.Add("--ignore-failed-sources");
            using var process = System.Diagnostics.Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(
                process.ExitCode == 0,
                $"{await output}{Environment.NewLine}{await error}");
        }
    }

    [Fact]
    public void Converter_StandaloneAliasReferences_ValidateConflictingTypes()
    {
        var directory = Path.Combine(
            AppContext.BaseDirectory,
            $"issue772-api-alias-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var firstPath = Path.Combine(directory, "First.dll");
        var secondPath = Path.Combine(directory, "Second.dll");
        try
        {
            EmitAssembly(firstPath, "First", 1);
            EmitAssembly(secondPath, "Second", 2);
            var result = new CSharpToCalorConverter(
                new ConversionOptions
                {
                    References =
                    [
                        new ConversionReference(
                            firstPath,
                            ["FirstAlias"]),
                        new ConversionReference(
                            secondPath,
                            ["SecondAlias"])
                    ]
                }).Convert(
                    """
                    extern alias FirstAlias;
                    extern alias SecondAlias;
                    public static class AliasHarness
                    {
                        public static int Get()
                            => new FirstAlias::Shared.Value().Number
                             + new SecondAlias::Shared.Value().Number;
                    }
                    """,
                    "AliasHarness.cs");
            Assert.True(result.Success, GetErrorMessage(result));
            Assert.Equal(2, result.Metadata.References.Count);
            var generated = CompileCalorToCSharp(result.CalorSource!);
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(generated, "AliasHarness.g.cs")],
                new GeneratedCSharpCompilationContext
                {
                    References = result.Metadata.References.Select(reference =>
                        new GeneratedCSharpReference(
                            reference.Path,
                            reference.Aliases))
                });
            Assert.True(
                validation.CompilationSuccess,
                string.Join("\n", validation.FormattedCompilationErrors));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static void EmitAssembly(
            string path,
            string assemblyName,
            int value)
        {
            var compilation = CSharpCompilation.Create(
                assemblyName,
                [CSharpSyntaxTree.ParseText(
                    $"namespace Shared; public sealed class Value {{ public int Number => {value}; }}")],
                GeneratedCSharpCompiler.References,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary));
            using var stream = File.Create(path);
            var emit = compilation.Emit(stream);
            Assert.True(
                emit.Success,
                string.Join("\n", emit.Diagnostics));
        }
    }

    [Fact]
    public void Converter_ScriptKind_PreservesWholeUnitAndFullParseMetadata()
    {
        var directory = Path.Combine(
            AppContext.BaseDirectory,
            $"issue772-script-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var referencePath = Path.Combine(directory, "Referenced.dll");
        var loadedPath = Path.Combine(directory, "loaded.csx");
        var scriptPath = Path.Combine(directory, "Script.csx");
        try
        {
            var referenceCompilation = CSharpCompilation.Create(
                "Referenced",
                [CSharpSyntaxTree.ParseText(
                    "public static class Referenced { public static int Value => 41; }")],
                GeneratedCSharpCompiler.References,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using (var stream = File.Create(referencePath))
            {
                var emit = referenceCompilation.Emit(stream);
                Assert.True(
                    emit.Success,
                    string.Join("\n", emit.Diagnostics));
            }
            File.WriteAllText(
                loadedPath,
                "public static class Loaded { public static int Value => 1; }");
            var script = """
                #r "Referenced.dll"
                #load "loaded.csx"
                #if FEATURE
                System.Console.WriteLine(Loaded.Value + Referenced.Value);
                #endif
                """;
            File.WriteAllText(scriptPath, script);
            var parseOptions = new CSharpParseOptions(
                    LanguageVersion.Preview,
                    DocumentationMode.Diagnose,
                    SourceCodeKind.Script,
                    ["FEATURE"])
                .WithFeatures(
                    new Dictionary<string, string>
                    {
                        ["test_feature"] = "enabled"
                    });
            var result = new CSharpToCalorConverter(new ConversionOptions
            {
                ParseOptions = parseOptions
            }).Convert(script, scriptPath);

            Assert.True(result.Success, GetErrorMessage(result));
            Assert.Equal("Script", result.Metadata.SourceCodeKind);
            Assert.Equal("Diagnose", result.Metadata.DocumentationMode);
            Assert.Equal("Preview", result.Metadata.LanguageVersion);
            Assert.Contains("FEATURE", result.Metadata.DefinedSymbols);
            Assert.Equal("enabled", result.Metadata.Features["test_feature"]);
            Assert.Equal(
                ConversionDirection.CSharpToCalor,
                CSharpToCalorConverter.DetectDirection(scriptPath));
            var generated = CompileCalorToCSharp(result.CalorSource!);
            Assert.StartsWith("#r \"Referenced.dll\"", generated);
            Assert.Contains("#load \"loaded.csx\"", generated);
            Assert.DoesNotContain("// <auto-generated>", generated);
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(generated, scriptPath)],
                new GeneratedCSharpCompilationContext
                {
                    LanguageVersion = LanguageVersion.Preview,
                    DocumentationMode = DocumentationMode.Diagnose,
                    SourceCodeKind = SourceCodeKind.Script,
                    PreprocessorSymbols = ["FEATURE"],
                    Features = result.Metadata.Features
                });
            Assert.True(
                validation.CompilationSuccess,
                string.Join("\n", validation.FormattedCompilationErrors));

            var inferred = new CSharpToCalorConverter(
                new ConversionOptions
                {
                    ParseOptions = new CSharpParseOptions(
                            LanguageVersion.Preview,
                            DocumentationMode.Diagnose,
                            SourceCodeKind.Regular,
                            ["FEATURE"])
                        .WithFeatures(result.Metadata.Features)
                }).Convert(script, scriptPath);
            Assert.True(inferred.Success, GetErrorMessage(inferred));
            Assert.Equal("Script", inferred.Metadata.SourceCodeKind);
            Assert.Equal(
                "enabled",
                inferred.Metadata.Features["test_feature"]);

            var missing = new CSharpToCalorConverter(new ConversionOptions
            {
                ParseOptions = parseOptions
            }).Convert(
                "#load \"missing.csx\"\nSystem.Console.WriteLine(1);",
                Path.Combine(directory, "Missing.csx"));
            Assert.False(missing.Success);
            Assert.Contains(
                missing.Issues,
                issue => issue.Message.Contains(
                    "missing.csx",
                    StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ProjectDiscovery_IncludesCsxFiles()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Directory.Build.props")))
            root = Directory.GetParent(root)!.FullName;
        var directory = Path.Combine(
            root,
            "artifacts",
            $"issue772-csx-discovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var scriptPath = Path.Combine(directory, "script.csx");
        await File.WriteAllTextAsync(
            scriptPath,
            "System.Console.WriteLine(42);");
        try
        {
            var plan = await new ProjectMigrator(
                new MigrationPlanOptions
                {
                    Parallel = false,
                    MergePartialClasses = false
                }).CreatePlanAsync(
                directory,
                MigrationDirection.CSharpToCalor);
            Assert.Contains(
                plan.Entries,
                entry => entry.SourcePath == scriptPath);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ScriptValidation_ValidatesEverySourceIndependently()
    {
        var directory = Path.Combine(
            Directory.GetCurrentDirectory(),
            "artifacts",
            $"script-validation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var firstPath = Path.Combine(directory, "First.csx");
            var secondPath = Path.Combine(directory, "Second.csx");
            await File.WriteAllTextAsync(
                firstPath,
                "System.Console.WriteLine(1);");
            await File.WriteAllTextAsync(
                secondPath,
                "#load \"missing.csx\"\nSystem.Console.WriteLine(2);");

            var validation = GeneratedCSharpCompiler.Validate(
                [
                    new GeneratedCSharpSource(
                        await File.ReadAllTextAsync(firstPath),
                        firstPath),
                    new GeneratedCSharpSource(
                        await File.ReadAllTextAsync(secondPath),
                        secondPath)
                ],
                new GeneratedCSharpCompilationContext
                {
                    SourceCodeKind = SourceCodeKind.Script
                });

            Assert.Contains(
                validation.CompilationErrors,
                diagnostic => diagnostic.Id == "CS1504"
                    && diagnostic.Location.SourceTree?.FilePath == secondPath);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ProjectMigration_ValidatesCsxIndependentlyWithFullParseOptions()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Directory.Build.props")))
            root = Directory.GetParent(root)!.FullName;
        var directory = Path.Combine(
            root,
            "artifacts",
            $"issue772-csx-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var loadedPath = Path.Combine(directory, "loaded.csx");
        var scriptPath = Path.Combine(directory, "script.csx");
        await File.WriteAllTextAsync(
            Path.Combine(directory, "Scripts.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup><Compile Include="*.csx" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(
            loadedPath,
            "public static class Loaded { public static int Value => 42; }");
        await File.WriteAllTextAsync(
            scriptPath,
            """
            #load "loaded.csx"
            #if FEATURE
            System.Console.WriteLine(Loaded.Value);
            #endif
            """);
        var restore = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        restore.ArgumentList.Add("restore");
        restore.ArgumentList.Add(Path.Combine(directory, "Scripts.csproj"));
        restore.ArgumentList.Add("--ignore-failed-sources");
        using (var process = System.Diagnostics.Process.Start(restore)!)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(
                process.ExitCode == 0,
                $"{await output}{Environment.NewLine}{await error}");
        }
        var migrator = new ProjectMigrator(new MigrationPlanOptions
        {
            Parallel = false,
            MergePartialClasses = false,
            DefinedSymbols = ["FEATURE"],
            DocumentationMode = DocumentationMode.Diagnose,
            LanguageVersion = LanguageVersion.Preview,
            ParseFeatures = new Dictionary<string, string>
            {
                ["test_feature"] = "enabled"
            }
        });

        try
        {
            var plan = await migrator.CreatePlanAsync(
                Path.Combine(directory, "Scripts.csproj"),
                MigrationDirection.CSharpToCalor);
            var report = await migrator.ExecuteAsync(plan);
            var script = Assert.Single(
                report.FileResults,
                result => result.SourcePath == scriptPath);
            Assert.True(
                script.Status is FileMigrationStatus.Success
                    or FileMigrationStatus.Partial,
                string.Join("\n", script.Issues));
            Assert.Equal("Script", script.Metadata!.SourceCodeKind);
            Assert.Equal("Diagnose", script.Metadata.DocumentationMode);
            Assert.Equal("enabled", script.Metadata.Features["test_feature"]);
            Assert.Contains("FEATURE", script.Metadata.DefinedSymbols);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ProjectMigration_UsesAggregateSiblingValidationOnly()
    {
        var directory = Path.Combine(
            TestArtifactsRoot(),
            $"aggregate-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var project = Path.Combine(directory, "Aggregate.csproj");
            await File.WriteAllTextAsync(
                project,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "A.cs"),
                "namespace Shared; public static class A { public static int Value() => B.Value(); }");
            await File.WriteAllTextAsync(
                Path.Combine(directory, "B.cs"),
                "namespace Shared; public static class B { public static int Value() => 42; }");
            await RestoreProject(project);

            var migrator = new ProjectMigrator(
                new MigrationPlanOptions
                {
                    Parallel = true,
                    MergePartialClasses = false
                });
            var plan = await migrator.CreatePlanAsync(
                project,
                MigrationDirection.CSharpToCalor);
            var report = await migrator.ExecuteAsync(plan);

            Assert.All(
                report.FileResults,
                result => Assert.True(
                    result.Status is FileMigrationStatus.Success
                        or FileMigrationStatus.Partial,
                    string.Join("\n", result.Issues)));
            Assert.True(File.Exists(Path.Combine(directory, "A.calr")));
            Assert.True(File.Exists(Path.Combine(directory, "B.calr")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ProjectDiscovery_UsesAuthoritativeCompileItemsIncludingNestedLinks()
    {
        var directory = Path.Combine(
            TestArtifactsRoot(),
            $"evaluated-project-{Guid.NewGuid():N}");
        var sibling = Path.Combine(directory, "Sibling");
        Directory.CreateDirectory(sibling);
        try
        {
            var project = Path.Combine(directory, "Root.csproj");
            await File.WriteAllTextAsync(
                project,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Include="Included.cs" />
                    <Compile Include="Removed.cs" />
                    <Compile Remove="Removed.cs" />
                    <Compile Include="Sibling/Linked.cs" Link="Linked.cs" />
                  </ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Included.cs"),
                "public class Included { }");
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Removed.cs"),
                "public class Removed { }");
            await File.WriteAllTextAsync(
                Path.Combine(sibling, "Sibling.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(
                Path.Combine(sibling, "Linked.cs"),
                "public class LinkedType { }");
            await RestoreProject(project);

            var migrator = new ProjectMigrator(
                new MigrationPlanOptions
                {
                    Parallel = false,
                    MergePartialClasses = false
                });
            var plan = await migrator.CreatePlanAsync(
                project,
                MigrationDirection.CSharpToCalor);

            Assert.Equal(2, plan.Entries.Count);
            Assert.Contains(
                plan.Entries,
                entry => entry.SourcePath
                    == Path.Combine(directory, "Included.cs"));
            Assert.Contains(
                plan.Entries,
                entry => entry.SourcePath
                    == Path.Combine(sibling, "Linked.cs"));
            Assert.DoesNotContain(
                plan.Entries,
                entry => entry.SourcePath
                    == Path.Combine(directory, "Removed.cs"));
            var report = await migrator.ExecuteAsync(plan);
            Assert.All(
                report.FileResults,
                migrated => Assert.True(
                    migrated.Status is FileMigrationStatus.Success
                        or FileMigrationStatus.Partial,
                    string.Join("\n", migrated.Issues)));
            var excludedReport = await new ProjectMigrator(
                new MigrationPlanOptions
                {
                    Parallel = false,
                    MergePartialClasses = false
                }).ExecuteAsync(new MigrationPlan
                {
                    ProjectPath = directory,
                    ProjectFilePath = project,
                    Direction =
                        MigrationDirection.CSharpToCalor,
                    Entries =
                    [
                        new MigrationPlanEntry
                        {
                            SourcePath = Path.Combine(
                                directory,
                                "Removed.cs"),
                            OutputPath = Path.Combine(
                                directory,
                                "Removed.calr"),
                            Convertibility =
                                FileConvertibility.Full
                        }
                    ]
                });
            Assert.Equal(
                FileMigrationStatus.Skipped,
                Assert.Single(excludedReport.FileResults)
                    .Status);
            var loose = await new ProjectMigrator(
                new MigrationPlanOptions
                {
                    Parallel = false,
                    MergePartialClasses = false
                }).CreatePlanAsync(
                    directory,
                    MigrationDirection.CSharpToCalor);
            Assert.Contains(
                loose.Entries,
                entry => entry.SourcePath
                    == Path.Combine(directory, "Included.cs"));
            Assert.Contains(
                loose.Entries,
                entry => entry.SourcePath
                    == Path.Combine(directory, "Removed.cs"));
            Assert.DoesNotContain(
                loose.Entries,
                entry => entry.SourcePath
                    == Path.Combine(sibling, "Linked.cs"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectMigration_UsesEffectiveSymbolsForErrorDirective(bool active)
    {
        var directory = Path.Combine(
            TestArtifactsRoot(),
            $"error-symbol-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var project = Path.Combine(directory, "Error.csproj");
            await File.WriteAllTextAsync(
                project,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <DefineConstants>{(active ? "ACTIVE" : "INACTIVE")}</DefineConstants>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Error.cs"),
                """
                #if ACTIVE
                #error active-error
                #endif
                public class ErrorHost { }
                """);
            await RestoreProject(project);
            var migrator = new ProjectMigrator(
                new MigrationPlanOptions
                {
                    Parallel = false,
                    MergePartialClasses = false
                });
            var plan = await migrator.CreatePlanAsync(
                project,
                MigrationDirection.CSharpToCalor);
            Assert.DoesNotContain(
                plan.Entries,
                entry => entry.Convertibility == FileConvertibility.Skip);

            var report = await migrator.ExecuteAsync(plan);
            var result = Assert.Single(report.FileResults);
            if (active)
            {
                Assert.Equal(FileMigrationStatus.Failed, result.Status);
                Assert.Contains(
                    result.Issues,
                    issue => issue.Message.Contains(
                        "active-error",
                        StringComparison.Ordinal));
            }
            else
            {
                Assert.True(
                    result.Status is FileMigrationStatus.Success
                        or FileMigrationStatus.Partial,
                    string.Join("\n", result.Issues));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ProjectMigration_ResolvesParallelCsCsxOutputCollisionBeforeWrites()
    {
        var directory = Path.Combine(
            TestArtifactsRoot(),
            $"output-collision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Foo.cs"),
                "public class Foo { }");
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Foo.csx"),
                "System.Console.WriteLine(1);");
            var migrator = new ProjectMigrator(
                new MigrationPlanOptions
                {
                    Parallel = true,
                    MaxParallelism = 4,
                    MergePartialClasses = false
                });
            var plan = await migrator.CreatePlanAsync(
                directory,
                MigrationDirection.CSharpToCalor);
            Assert.Equal(
                2,
                plan.Entries.Count);
            Assert.Equal(
                2,
                plan.Entries.Select(entry => entry.OutputPath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count());

            var report = await migrator.ExecuteAsync(plan);

            Assert.Equal(2, report.FileResults.Count);
            Assert.All(
                report.FileResults,
                result =>
                {
                    Assert.NotEqual(FileMigrationStatus.Failed, result.Status);
                    Assert.DoesNotContain(
                        result.Issues,
                        issue => issue.Feature == "migration-output-collision");
                });
            Assert.All(
                plan.Entries,
                entry => Assert.True(File.Exists(entry.OutputPath)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task RestoreProject(string project)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("restore");
        startInfo.ArgumentList.Add(project);
        startInfo.ArgumentList.Add("--ignore-failed-sources");
        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(
            process.ExitCode == 0,
            $"{await output}{Environment.NewLine}{await error}");
    }

    private static string TestArtifactsRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(
                   root,
                   "Directory.Build.props")))
            root = Directory.GetParent(root)!.FullName;
        return Path.Combine(root, "artifacts");
    }

    [Fact]
    public void Converter_MalformedUnmatchedDirective_FailsExplicitly()
    {
        var result = new CSharpToCalorConverter().Convert(
            "#endif\npublic class Broken { }",
            "BrokenDirective.cs");

        Assert.False(result.Success);
        Assert.Contains(
            result.Issues,
            issue => issue.Message.Contains(
                "CS1028",
                StringComparison.Ordinal)
                || issue.Message.Contains(
                    "Unexpected preprocessor directive",
                    StringComparison.OrdinalIgnoreCase));

        var selected = new CSharpToCalorConverter(new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy,
            PreprocessorMode =
                PreprocessorConversionMode.SelectActiveBranchLossy
        }).Convert(
            "#endif\npublic class Broken { }",
            "BrokenSelected.cs");
        Assert.False(selected.Success);
        Assert.Contains(
            selected.Issues,
            issue => issue.Feature
                == "malformed-preprocessor-directive");

        var unterminatedSelected = new CSharpToCalorConverter(
            new ConversionOptions
            {
                Fidelity = ConversionFidelity.Lossy,
                PreprocessorMode =
                    PreprocessorConversionMode.SelectActiveBranchLossy
            }).Convert(
                "#if true\npublic class Unterminated { }",
                "UnterminatedSelected.cs");
        Assert.False(unterminatedSelected.Success);
        Assert.Contains(
            unterminatedSelected.Issues,
            issue => issue.Feature
                == "malformed-preprocessor-directive");
    }

    [Fact]
    public void Converter_CompilationUnitAttributesPrecedeNamespace_ExternsStayOpaque()
    {
        const string attributed = """
            [assembly: System.CLSCompliant(true)]
            namespace Attributed { public class C { } }
            """;
        var attributeResult = new CSharpToCalorConverter().Convert(
            attributed,
            "Attributed.cs");
        Assert.True(attributeResult.Success, GetErrorMessage(attributeResult));
        var attributeGenerated = CompileCalorToCSharp(
            attributeResult.CalorSource!);
        Assert.Empty(attributeResult.Losses);
        Assert.Contains("[@assembly:System.CLSCompliant(true)]", attributeResult.CalorSource);
        var root = CSharpSyntaxTree.ParseText(attributeGenerated).GetCompilationUnitRoot();
        Assert.Equal("[assembly: System.CLSCompliant(true)]", Assert.Single(root.AttributeLists).ToString());
        Assert.IsAssignableFrom<BaseNamespaceDeclarationSyntax>(Assert.Single(root.Members));

        const string externSource = """
            extern alias External;
            public class UsesExtern { }
            """;
        var externResult = new CSharpToCalorConverter(new ConversionOptions
        {
            ValidateRoundTripCSharp = false
        }).Convert(externSource, "Extern.cs");
        Assert.True(externResult.Success, GetErrorMessage(externResult));
        var externGenerated = CompileCalorToCSharp(externResult.CalorSource!);
        Assert.StartsWith("extern alias External;", externGenerated);
    }

    [Fact]
    public void UnitAttributes_KeepMetadataOrderTargetsAndArgumentBindings()
    {
        const string source = """
            using System;
            using System.Reflection;
            [assembly: AssemblyMetadata("one", "${literal}"), AssemblyMetadata("two", "π\\path\n\"quoted\"\t\r")]
            [module: CLSCompliant(false)]
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Friend", AllInternalsVisible = false)]
            [assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(System.Collections.Generic.List<>))]
            """;
        var result = new CSharpToCalorConverter().Convert(source, "Metadata.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Empty(result.Losses);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        var compilation = CSharpCompilation.Create("AttributeProbe", [CSharpSyntaxTree.ParseText(generated)],
            GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        var assembly = System.Reflection.Assembly.Load(stream.ToArray());
        Assert.Equal(new (string, string?)[] { ("one", "${literal}"), ("two", "π\\path\n\"quoted\"\t\r") },
            assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
                .Cast<System.Reflection.AssemblyMetadataAttribute>().Select(a => (a.Key, a.Value)));
        Assert.False(Assert.Single(assembly.ManifestModule.GetCustomAttributes(typeof(CLSCompliantAttribute), false)
            .Cast<CLSCompliantAttribute>()).IsCompliant);
        var friend = Assert.Single(assembly.GetCustomAttributes(typeof(System.Runtime.CompilerServices.InternalsVisibleToAttribute), false)
            .Cast<System.Runtime.CompilerServices.InternalsVisibleToAttribute>());
        Assert.Equal("Friend", friend.AssemblyName);
        Assert.False(friend.AllInternalsVisible);
        Assert.Contains(typeof(List<>), assembly.GetForwardedTypes());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnitAttribute_BindsGlobalAliasOutsideNamespace(bool shadowed)
    {
        var source = $$"""
            global using Label = System.Reflection.AssemblyTitleAttribute;
            [assembly: Label("outer")]
            namespace Witness
            {
                {{(shadowed ? "using Label = System.Reflection.AssemblyDescriptionAttribute;" : "")}}
                public class Example {}
            }
            """;
        var conversion = new CSharpToCalorConverter().Convert(source, "Aliases.cs");
        Assert.True(conversion.Success, GetErrorMessage(conversion));
        if (shadowed)
        {
            Assert.Equal("namespace-topology", Assert.Single(conversion.Losses).Feature);
            Assert.Equal(source, Assert.Single(conversion.Ast!.InteropBlocks).CSharpCode);
        }
        else
        {
            Assert.Empty(conversion.Losses);
            Assert.Contains("[@assembly:Label(\"outer\")]", conversion.CalorSource);
        }

        AssertTitle(CompileCalorToCSharp(conversion.CalorSource!));
        if (shadowed)
        {
            AssertTitle(CompileCalorToCSharp("""
                module Aliases Witness block
                  global using Label = System.Reflection.AssemblyTitleAttribute
                  [@assembly:Label("outer")]
                  namespace using Label = System.Reflection.AssemblyDescriptionAttribute
                  class Example
                """));
        }

        static void AssertTitle(string generated)
        {
            var compilation = CSharpCompilation.Create("AliasProbe", [CSharpSyntaxTree.ParseText(generated)],
                GeneratedCSharpCompiler.References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
            var title = Assert.Single(compilation.Assembly.GetAttributes());
            Assert.Equal("System.Reflection.AssemblyTitleAttribute", title.AttributeClass!.ToDisplayString());
            Assert.Equal("outer", Assert.Single(title.ConstructorArguments).Value);
        }
    }

    [Theory]
    [InlineData("[assembly: System.Reflection.AssemblyMetadata(value: \"v\", key: \"k\")]")]
    [InlineData("[assembly: System.Reflection.AssemblyTitle(nameof(System))]")]
    [InlineData("[assembly: System.CLSCompliant(true)]\r\n#if OTHER\r\n[module: System.CLSCompliant(false)]\r\n#endif")]
    [InlineData("#if OTHER\n[assembly: System.CLSCompliant(true)]\n#endif\nnamespace Example { class C {} }")]
    public void UnsupportedUnitMetadata_PreservesExactSource(string source)
    {
        var result = new CSharpToCalorConverter().Convert(source, "Original.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Equal("compilation-unit-attribute", Assert.Single(result.Losses).Feature);
        Assert.Equal(source, Assert.Single(result.Ast!.InteropBlocks).CSharpCode);
    }

    [Theory]
    [InlineData("[@System.Serializable]")]
    [InlineData("[@return:System.Serializable]")]
    [InlineData("[@assembly:System.CLSCompliant(true)]\n  using System")]
    public void InvalidUnitAttributePlacement_IsDiagnosed(string body)
    {
        var diagnostics = new DiagnosticBag();
        var tokens = new Lexer("module Invalid\n  " + body, diagnostics).TokenizeAllForParser();
        new Parser(tokens, diagnostics).Parse();
        Assert.Contains(diagnostics, d => d.Code == DiagnosticCode.UnexpectedToken);
    }

    [Fact]
    public void Converter_NullableDirective_DoesNotReceiveGeneratedNullableOverride()
    {
        const string csharp = """
            #nullable disable
            public class NullableContext
            {
                public string Value;
            }
            """;
        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "NullableContext.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.Equal(1, generated.Split("#nullable").Length - 1);
        Assert.Contains("#nullable disable", generated);
        Assert.DoesNotContain("#nullable enable", generated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConditionalReceiver_BindsBothLambdaReturnsRegardlessOfInitialSymbols(bool defined)
    {
        const string source = """
            using System;
            public static class Filter
            {
                public static Func<string, bool> Match(string prefix)
                {
                    return Wrap(s => s != null && s
            #if SPAN
                        .AsSpan()
            #endif
                        .StartsWith(prefix));
                }
                private static Func<string, bool> Wrap(Func<string, bool> f) => f;
            }
            """;
        var result = new CSharpToCalorConverter(new ConversionOptions
        {
            DefinedSymbols = defined ? ["SPAN"] : []
        }).Convert(source, "Filter.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Empty(result.Losses);
        Assert.Contains("pp SPAN", result.CalorSource);
        var generated = CompileCalorToCSharp(result.CalorSource!);
        foreach (var symbols in new[] { Array.Empty<string>(), new[] { "SPAN" } })
        {
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(generated, "Filter.g.cs")],
                new GeneratedCSharpCompilationContext { PreprocessorSymbols = symbols });
            Assert.True(validation.CompilationSuccess, string.Join("\n", validation.FormattedCompilationErrors));
            var root = CSharpSyntaxTree.ParseText(generated,
                new CSharpParseOptions(preprocessorSymbols: symbols)).GetRoot();
            var calls = root.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
            Assert.Equal(symbols.Length, calls.Count(c => c.Expression.ToString().EndsWith(".AsSpan")));
            Assert.Single(calls, c => c.Expression.ToString().EndsWith(".StartsWith"));
        }
    }

    [Fact]
    public void ConditionalReceiver_UnmodeledFragmentRetainsWholeMethod()
    {
        const string source = """
            using System;
            public class Filter
            {
                public Func<string, bool> Match()
                {
                    return s => s
            #if FEATURE
                        .Replace("x", "y")
            #endif
                        .StartsWith("y");
                }
            }
            """;
        var result = new CSharpToCalorConverter().Convert(source, "Filter.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains(result.Losses, loss => loss.Feature == "conditional-unmodeled-placement");
        Assert.Contains("#if FEATURE", result.CalorSource);
        Assert.Contains(".Replace(\"x\", \"y\")", result.CalorSource);
        Assert.Contains("#endif", result.CalorSource);
    }

    [Fact]
    public void Converter_LineDirective_UsesWholeUnitPassthroughForExactPosition()
    {
        const string csharp = """
            #line 200 "mapped.cs"
            public class Mapped { }
            """;
        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "Mapped.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        var generated = CompileCalorToCSharp(result.CalorSource!);
        Assert.StartsWith("#line 200 \"mapped.cs\"", generated);
        Assert.DoesNotContain("// <auto-generated>", generated);
    }

    [Fact]
    public void Converter_DirectiveBetweenAttributeAndDeclaration_PreservesDeclarationVerbatim()
    {
        const string csharp = """
            [System.Obsolete]
            #nullable disable
            public class AttributedNullable { }
            """;
        var result = new CSharpToCalorConverter().Convert(
            csharp,
            "AttributedNullable.cs");
        Assert.True(result.Success, GetErrorMessage(result));
        Assert.Contains("raw ", result.CalorSource);
        Assert.Contains("[System.Obsolete]", result.CalorSource);
        Assert.Contains("#nullable disable", result.CalorSource);
        Assert.Contains(
            result.Losses,
            loss => loss.Feature == "conditional-unmodeled-placement"
                || loss.Kind == ConversionLossKind.InteropPreserved);
    }
}
