using Calor.Compiler.Diagnostics;
using Xunit;

namespace Calor.Compiler.Tests.Analysis;

/// <summary>
/// A pattern assigns the variables it introduces before any code that can name them
/// runs, so reading one is never an uninitialized use (#2287). An ordinary local that
/// shares its name is a different variable and is still checked.
/// </summary>
public sealed class PatternVariableDataflowTests
{
    [Theory]
    [InlineData("int", "var v when v > 100", "v")]
    [InlineData("object", "int v when v > 100", "v")]
    [InlineData("Point", "{X: var v, Y: 1} when v > 100", "v")]
    [InlineData("Point", "Point {X: var v} whole when v > 100", "whole.Y")]
    [InlineData("int[]", "[var v, ..var rest] when v > 100", "rest.Length")]
    public void MatchPatternVariable_IsNotReportedUninitialized(
        string type, string pattern, string result)
    {
        var diagnostics = Analyze($$"""
            module Patterns Patterns
              class Point public
                field int:X public
                field int:Y public

              func Expression public ({{type}}:value) → int
                ! alloc
                return match value
                  case {{pattern}} → {{result}}
                  case _ → 0

              func Statement public ({{type}}:value) → int
                ! alloc
                match value
                  case {{pattern}}
                    return {{result}}
                  case _
                    return 0

            """);

        AssertNoErrorsOrUninitializedUses(diagnostics);
    }

    [Fact]
    public void IsPatternVariable_IsNotReportedUninitialized()
    {
        var diagnostics = Analyze("""
            module Patterns Patterns
              func Branch public (object:value) → int
                !
                if value is int v && v > 3
                  return v
                return 0

              func Conditional public (object:value) → int
                !
                return value is int v ? v : 0

            """);

        AssertNoErrorsOrUninitializedUses(diagnostics);
    }

    [Theory]
    [InlineData("v > missing", "v")]
    [InlineData("v > 1", "missing")]
    public void UninitializedLocalReadInAMatchCase_IsStillReported(string guard, string result)
    {
        var diagnostics = Analyze($$"""
            module Patterns Patterns
              func Expression public (int:value) → int
                !
                var int:missing
                return match value
                  case var v when {{guard}} → {{result}}
                  case _ → 0

              func Statement public (int:value) → int
                !
                var int:missing
                match value
                  case var v when {{guard}}
                    return {{result}}
                  case _
                    return 0

            """);

        AssertUninitializedUses(diagnostics, "missing", count: 2);
    }

    [Fact]
    public void UninitializedLocalSharingAPatternVariableName_IsStillReported()
    {
        // Only the read in the second case names the outer local.
        var diagnostics = Analyze("""
            module Patterns Patterns
              func Statement public (int:value) → int
                !
                var int:v
                match value
                  case var v when v > 1
                    return v
                  case _
                    return v

            """);

        var finding = AssertUninitializedUses(diagnostics, "v", count: 1);
        Assert.Equal(9, finding.Span.Line);
    }

    private static Diagnostic AssertUninitializedUses(
        IReadOnlyList<Diagnostic> diagnostics, string name, int count)
    {
        var findings = diagnostics
            .Where(diagnostic => diagnostic.Code == DiagnosticCode.UninitializedVariable)
            .ToArray();
        Assert.Equal(count, findings.Length);
        Assert.All(findings, finding =>
        {
            Assert.Equal(DiagnosticSeverity.Error, finding.Severity);
            Assert.Contains($"'{name}' is used before initialization", finding.Message);
        });
        return findings[0];
    }

    private static void AssertNoErrorsOrUninitializedUses(IReadOnlyList<Diagnostic> diagnostics) =>
        Assert.DoesNotContain(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCode.UninitializedVariable
            || diagnostic.Severity == DiagnosticSeverity.Error);

    private static IReadOnlyList<Diagnostic> Analyze(string source) =>
        Compiler.Program.Compile(source, "pattern-variables.calr", new CompilationOptions
        {
            EnableVerificationAnalyses = true,
        }).Diagnostics.ToArray();
}
