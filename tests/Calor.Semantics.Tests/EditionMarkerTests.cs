using Calor.Compiler;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Formatting;
using Calor.Compiler.Migration;
using Xunit;

namespace Calor.Semantics.Tests;

/// <summary>
/// The per-module edition marker mechanism (<c>docs/design/0.32-edition-marker.md</c>).
/// The first edition, 2026, is declared (#1846). Tests that model other edition sets use
/// <see cref="Editions.DeclareForTesting"/>.
/// </summary>
public class EditionMarkerTests
{
    private const int TestEdition = 2026;

    private static CompilationResult Compile(string declarations, string body = "return 42") =>
        Program.Compile($$"""
            module Editioned
            {{declarations}}
              func Answer public () → int
                !
                {{body}}
            """, "editioned.calr");

    [Fact]
    public void Edition2026_IsDeclared_AndGeneratesSameCSharpAsUnmarkedModule()
    {
        Assert.Equal([2026], Editions.Declared);

        var unmarked = Compile("");
        var marked = Compile("  edition 2026");

        Assert.False(marked.HasErrors, string.Join("\n", marked.Diagnostics));
        Assert.DoesNotContain(marked.Diagnostics, d => d.Code.StartsWith("Calor070", StringComparison.Ordinal));
        Assert.Equal(unmarked.GeneratedCode, marked.GeneratedCode);
        Assert.Equal(2026, marked.Ast?.DeclaredEdition?.Edition);
    }

    [Fact]
    public void UndeclaredYear_IsCalor0706_NamingTheDeclaredEdition()
    {
        var result = Compile("  edition 2027");

        var error = Assert.Single(result.Diagnostics.Errors);
        Assert.Equal(DiagnosticCode.EditionUnknown, error.Code);
        Assert.Contains("Unknown edition '2027'. Known editions: 2026.", error.Message);
        Assert.Equal(2, error.Span.Line);
        Assert.Empty(result.GeneratedCode);
    }

    [Fact]
    public void WithNoDeclaredEdition_EveryMarkerIsUnknown()
    {
        using var _ = Editions.DeclareForTesting();
        var result = Compile($"  edition {TestEdition}");

        var error = Assert.Single(result.Diagnostics.Errors);
        Assert.Equal(DiagnosticCode.EditionUnknown, error.Code);
        Assert.Contains("No edition has been declared yet", error.Message);
    }

    [Fact]
    public void KnownEditionMarker_GeneratesSameCSharpAsUnmarkedModule()
    {
        using var _ = Editions.DeclareForTesting(TestEdition);
        var unmarked = Compile("");
        var marked = Compile($"  edition {TestEdition}");

        Assert.False(marked.HasErrors, string.Join("\n", marked.Diagnostics));
        Assert.DoesNotContain(marked.Diagnostics, d => d.Code.StartsWith("Calor070", StringComparison.Ordinal));
        Assert.Equal(unmarked.GeneratedCode, marked.GeneratedCode);
        Assert.Equal(TestEdition, marked.Ast?.DeclaredEdition?.Edition);
        Assert.Empty(marked.Ast!.DeclaredEdition!.OptIns);
        Assert.Null(unmarked.Ast?.DeclaredEdition);
    }

    [Fact]
    public void UnknownEdition_IsCalor0706_AndNoCSharpIsGenerated()
    {
        using var _ = Editions.DeclareForTesting(TestEdition);
        var result = Compile($"  edition {TestEdition + 1}");

        var error = Assert.Single(result.Diagnostics.Errors);
        Assert.Equal(DiagnosticCode.EditionUnknown, error.Code);
        Assert.Contains($"Known editions: {TestEdition}", error.Message);
        Assert.Empty(result.GeneratedCode);
    }

    [Theory]
    [InlineData("edition")]
    [InlineData("edition next")]
    [InlineData("edition \"2026\"")]
    [InlineData("edition 2026.0")]
    [InlineData("edition 02026")]
    [InlineData("edition 0x7EA")]
    [InlineData("edition 2026L")]
    [InlineData("edition -2026")]
    [InlineData("edition 2026 NullGaps")]
    [InlineData("edition 2026 7")]
    [InlineData("edition 2026 a.b")]
    public void MalformedMarker_IsCalor0707_AndDoesNotConsumeNextFunction(string declaration)
    {
        using var _ = Editions.DeclareForTesting(TestEdition);
        var result = Compile("  " + declaration);

        var error = Assert.Single(result.Diagnostics.Errors);
        Assert.Equal(DiagnosticCode.EditionInvalidDeclaration, error.Code);
        Assert.Null(result.Ast?.DeclaredEdition);
        Assert.Equal("Answer", Assert.Single(result.Ast!.Functions).Name);
        Assert.Empty(result.GeneratedCode);
    }

    [Fact]
    public void MarkerAfterFirstMember_IsCalor0707()
    {
        using var _ = Editions.DeclareForTesting(TestEdition);
        var result = Program.Compile($$"""
            module Late
              func Answer public () → int
                !
                return 42
              edition {{TestEdition}}
            """, "late.calr");

        var error = Assert.Single(result.Diagnostics.Errors);
        Assert.Equal(DiagnosticCode.EditionInvalidDeclaration, error.Code);
        Assert.Contains("first member", error.Message);
    }

    [Theory]
    [InlineData("  edition 2026\n  edition 2026", 1)]
    [InlineData("  edition oops\n  edition 2026", 2)]
    public void DuplicateMarker_IsCalor0708_AndNeverReplacesTheFirst(string declarations, int errors)
    {
        using var _ = Editions.DeclareForTesting(TestEdition);
        var result = Compile(declarations);

        Assert.Equal(errors, result.Diagnostics.Errors.Count);
        var duplicate = Assert.Single(result.Diagnostics.Errors, e => e.Code == DiagnosticCode.EditionDuplicateDeclaration);
        Assert.Equal(3, duplicate.Span.Line);
        Assert.Equal(errors == 1 ? TestEdition : null, result.Ast?.DeclaredEdition?.Edition);
        Assert.Empty(result.GeneratedCode);
    }

    [Fact]
    public void OptInNames_AreCalor0709_UntilOneIsImplemented()
    {
        using var _ = Editions.DeclareForTesting(TestEdition);
        var result = Compile($"  edition {TestEdition} nullgaps nullgaps");

        Assert.Equal(2, result.Diagnostics.Errors.Count);
        Assert.All(result.Diagnostics.Errors, e => Assert.Equal(DiagnosticCode.EditionOptInInvalid, e.Code));
        Assert.Contains(result.Diagnostics.Errors, e => e.Message.Contains("Unknown edition opt-in 'nullgaps'", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics.Errors, e => e.Message.Contains("repeated", StringComparison.Ordinal));
        Assert.Equal(["nullgaps", "nullgaps"], result.Ast?.DeclaredEdition?.OptIns);
        Assert.Empty(result.GeneratedCode);
    }

    [Theory]
    [InlineData("  semver \"2.0.0\"\n  edition 2026", "  semver \"2.0.0\"\n  edition 2026\n")]
    [InlineData("  edition 2026\n  semver \"2.0.0\"", "  edition 2026\n  semver \"2.0.0\"\n")]
    [InlineData("  edition 2026", "module Editioned\n  edition 2026\n")]
    public void Marker_RoundTripsThroughCalorEmitter_InTheOrderItWasRead(string declarations, string expected)
    {
        using var _ = Editions.DeclareForTesting(TestEdition);
        var original = Compile(declarations);
        Assert.False(original.HasErrors, string.Join("\n", original.Diagnostics));

        var emitted = new CalorEmitter().Emit(original.Ast!).ReplaceLineEndings("\n");
        Assert.Contains(expected, emitted);

        var final = Program.Compile(emitted, "editioned.calr");
        Assert.False(final.HasErrors, string.Join("\n", final.Diagnostics));
        var before = original.Ast!.DeclaredEdition!;
        var after = final.Ast!.DeclaredEdition!;
        Assert.Equal(before.Edition, after.Edition);
        Assert.Equal(before.OptIns, after.OptIns);
        Assert.Equal(before.PrecedesSemanticsVersion, after.PrecedesSemanticsVersion);
        Assert.Equal(original.GeneratedCode, final.GeneratedCode);
    }

    [Fact]
    public void FormatCheck_LeavesMarkedModuleUnchanged()
    {
        using var _ = Editions.DeclareForTesting(TestEdition);
        var source = $$"""
            module Editioned
              edition {{TestEdition}}
              func Answer public () → int
                !
                return 42

            """;

        var result = new CalorFormatter().FormatSource(source, "editioned.calr");

        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.False(result.UsedConservativeFallback, result.ConservativeFallbackReason);
        Assert.Equal(source, result.Formatted);
    }

    [Fact]
    public void EditionIsNotReserved_ParametersLocalsAndMembersMayUseIt()
    {
        var result = Program.Compile("""
            module Names
              func edition public (int:edition) → int
                !
                let int:twice = edition * 2
                return twice
            """, "names.calr");

        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.Null(result.Ast?.DeclaredEdition);
        Assert.Contains("edition", result.GeneratedCode);
    }

    [Fact]
    public void ModuleWithoutMarker_IsUnchanged()
    {
        var result = Compile("");

        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.Null(result.Ast?.DeclaredEdition);
        Assert.Contains("42", result.GeneratedCode);
    }
}
