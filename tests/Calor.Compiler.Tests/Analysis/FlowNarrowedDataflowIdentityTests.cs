using Calor.Compiler.Diagnostics;
using Xunit;

namespace Calor.Compiler.Tests.Analysis;

/// <summary>
/// A successful null test makes the binder read the tested variable through a
/// flow-narrowed copy: a second symbol with its own ID that shares the original's
/// storage. Dataflow facts belong to the storage, so a definition or a read
/// through either symbol must count for the other.
/// </summary>
public sealed class FlowNarrowedDataflowIdentityTests
{
    private const string Types = """
          class Text public
            field int:Size public

        """;

    [Fact]
    public void NullGuardedReferenceParameter_IsNotReportedUninitialized()
    {
        var diagnostics = Analyze("""
            module Guarded Guarded
              func SafeNullCheck public (Text?:maybeNull) → int
                !
                if maybeNull != null
                  return maybeNull.Size
                else
                  return 0

            """ + Types);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void NullGuardedNullableValueParameter_IsNotReportedUninitialized()
    {
        var diagnostics = Analyze("""
            module Guarded Guarded
              func SafeNullableCheck public (int?:maybeValue) → int
                !
                if maybeValue != null
                  return maybeValue ?? 0
                else
                  return 0

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void NullGuardedParameterAfterEarlyReturn_IsNotReportedUninitialized()
    {
        var diagnostics = Analyze("""
            module Guarded Guarded
              func AfterEarlyReturn public (Text?:maybeNull) → int
                !
                if maybeNull == null
                  return 0
                return maybeNull.Size

            """ + Types);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void NullGuardedInitializedLocal_IsNeitherUninitializedNorADeadStore()
    {
        var diagnostics = Analyze("""
            module Guarded Guarded
              func GuardedLocal public (Text?:source) → int
                !
                let Text?:candidate = source
                if candidate != null
                  return candidate.Size
                return 0

            """ + Types);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void NullGuardedLocalAssignedOnEveryPath_IsNotReportedUninitialized()
    {
        var diagnostics = Analyze("""
            module Guarded Guarded
              func AssignedOnEveryPath public (Text?:first, Text?:second, bool:useFirst) → int
                !
                var Text?:candidate
                if useFirst
                  set candidate first
                else
                  set candidate second
                if candidate != null
                  return candidate.Size
                return 0

            """ + Types);

        // Not AssertNoDataflowFindings: a declaration without an initializer that every
        // path then assigns draws a Calor0902 warning with or without a null test.
        Assert.DoesNotContain(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCode.UninitializedVariable);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void UninitializedLocal_IsStillReported()
    {
        var diagnostics = Analyze("""
            module Unguarded Unguarded
              func ReadsBeforeWrite public () → int
                !
                var int:total
                return total

            """);

        var finding = Assert.Single(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCode.UninitializedVariable);
        Assert.Equal(DiagnosticSeverity.Error, finding.Severity);
        Assert.Contains("'total' is used before initialization", finding.Message);
    }

    [Fact]
    public void NullGuardedUninitializedLocal_IsStillReported()
    {
        // The guard narrows the type; it does not initialize the storage. Both the
        // test and the guarded read are uses of a variable nothing has written.
        var diagnostics = Analyze("""
            module Unguarded Unguarded
              func GuardsBeforeWrite public () → int
                !
                var Text?:candidate
                if candidate != null
                  return candidate.Size
                return 0

            """ + Types);

        var findings = diagnostics
            .Where(diagnostic => diagnostic.Code == DiagnosticCode.UninitializedVariable)
            .ToArray();
        Assert.Equal(2, findings.Length);
        Assert.All(findings, finding =>
        {
            Assert.Equal(DiagnosticSeverity.Error, finding.Severity);
            Assert.Contains("'candidate' is used before initialization", finding.Message);
        });
        Assert.Equal([5, 6], findings.Select(finding => finding.Span.Line).Order());
    }

    private static IReadOnlyList<Diagnostic> Analyze(string source)
    {
        var result = Compiler.Program.Compile(source, "flow-narrowed.calr", new CompilationOptions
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
