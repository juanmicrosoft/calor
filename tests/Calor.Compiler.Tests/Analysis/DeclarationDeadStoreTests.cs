using Calor.Compiler.Diagnostics;
using Xunit;

namespace Calor.Compiler.Tests.Analysis;

/// <summary>
/// A declaration without an initializer stores no value, so it cannot be a dead
/// store. Only a declaration with an initializer or an assignment can be one.
/// </summary>
public sealed class DeclarationDeadStoreTests
{
    [Fact]
    public void DeclarationAssignedOnEveryPath_IsNotADeadStore()
    {
        var diagnostics = Analyze("""
            module Stores Stores
              func Pick public (int:first, int:second, bool:useFirst) → int
                !
                var int:total
                if useFirst
                  set total first
                else
                  set total second
                return total

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void DeclarationAssignedOnceThenRead_IsNotADeadStore()
    {
        var diagnostics = Analyze("""
            module Stores Stores
              func Copy public (int:value) → int
                !
                var int:total
                set total value
                return total

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void DeclarationNeverAssigned_IsNotADeadStore()
    {
        var diagnostics = Analyze("""
            module Stores Stores
              func Ignore public (int:value) → int
                !
                var int:total
                return value

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void AssignmentNeverRead_IsReportedOnTheAssignmentOnly()
    {
        var diagnostics = Analyze("""
            module Stores Stores
              func Discard public (int:value) → int
                !
                var int:total
                set total value
                return value

            """);

        var finding = Assert.Single(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCode.DeadStore);
        Assert.Equal(DiagnosticSeverity.Warning, finding.Severity);
        Assert.Contains("Assignment to 'total' is never read", finding.Message);
        Assert.Equal(5, finding.Span.Line);
    }

    [Fact]
    public void InitializerOverwrittenBeforeRead_IsStillReported()
    {
        var diagnostics = Analyze("""
            module Stores Stores
              func Overwrite public (int:value) → int
                !
                var int:total = 0
                set total value
                return total

            """);

        var finding = Assert.Single(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCode.DeadStore);
        Assert.Contains("Assignment to 'total' is never read", finding.Message);
        Assert.Equal(4, finding.Span.Line);
    }

    private static IReadOnlyList<Diagnostic> Analyze(string source)
    {
        var result = Compiler.Program.Compile(source, "declaration-dead-store.calr", new CompilationOptions
        {
            EnableVerificationAnalyses = true,
        });
        return result.Diagnostics.ToArray();
    }

    private static void AssertNoDataflowFindings(IReadOnlyList<Diagnostic> diagnostics)
    {
        Assert.DoesNotContain(diagnostics, diagnostic =>
            diagnostic.Code is DiagnosticCode.UninitializedVariable or DiagnosticCode.DeadStore);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }
}
