using Calor.Compiler.Diagnostics;
using Xunit;

namespace Calor.Compiler.Tests.Analysis;

/// <summary>
/// Fields and properties are not owned by one call of the function that names
/// them. They hold a value before the function starts, and a write to them can be
/// read after it returns. The initialization and dead-store analyses apply to
/// parameters and locals only.
/// </summary>
public sealed class MemberStorageDataflowTests
{
    [Theory]
    [InlineData("return Current")]
    [InlineData("return this.Current")]
    public void InstanceFieldRead_IsNotReportedUninitialized(string body)
    {
        var diagnostics = Analyze($$"""
            module Members Members
              class Holder public
                field Text?:Current public

                func Raw public () → Text?
                  !
                  {{body}}

              class Text public
                field int:Size public

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Theory]
    [InlineData("int", "0")]
    [InlineData("List<int>", "new List<int>()")]
    public void InitializedFieldRead_IsNotReportedUninitialized(string type, string initializer)
    {
        // The two programs reported in #1925.
        var diagnostics = Analyze($$"""
            module FieldInit
              class Holder
                field {{type}}:_value private = {{initializer}}
                func Get public () → {{type}}
                  !
                  return _value

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void InheritedFieldRead_IsNotReportedUninitialized()
    {
        var diagnostics = Analyze("""
            module Members Members
              class Base public
                field int:Count public

              class Derived public
                extends Base

                func Get public () → int
                  !
                  return Count

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void UninitializedLocalShadowingAField_IsStillReported()
    {
        var diagnostics = Analyze("""
            module Members Members
              class Holder public
                field int:count public = 0

                func Get public () → int
                  !
                  var int:count
                  return count

            """);

        var finding = Assert.Single(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCode.UninitializedVariable);
        Assert.Equal(DiagnosticSeverity.Error, finding.Severity);
        Assert.Contains("'count' is used before initialization", finding.Message);
    }

    [Fact]
    public void StaticFieldRead_IsNotReportedUninitialized()
    {
        var diagnostics = Analyze("""
            module Members Members
              class Holder public
                field int:Shared public static

                func ReadShared public () → int
                  !
                  return Shared

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void PropertyRead_IsNotReportedUninitialized()
    {
        var diagnostics = Analyze("""
            module Members Members
              class Holder public
                property int:Total public
                  get
                  set

                func ReadTotal public () → int
                  !
                  return Total

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void NullGuardedFieldRead_IsNotReportedUninitialized()
    {
        // The guarded read goes through a flow-narrowed copy whose storage is the field.
        var diagnostics = Analyze("""
            module Members Members
              class Holder public
                field Text?:Current public

                func Size public () → int
                  !
                  if Current != null
                    return Current.Size
                  return 0

              class Text public
                field int:Size public

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void FieldCapturedByLambda_IsNotReportedUninitialized()
    {
        var diagnostics = Analyze("""
            module Members Members
              class Holder public
                field int:Offset public

                func Shift public (int:value) → int
                  ! alloc
                  let Func<int,int>:shift ! = (int:x) ! => x - Offset
                  return shift(value)

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Theory]
    [InlineData("field int:Count public", "set Count value")]
    [InlineData("field int:Count public", "set this.Count value")]
    [InlineData("field int:Count public static", "set Count value")]
    [InlineData("property int:Count public\n      get\n      set", "set Count value")]
    public void MemberWrite_IsNotADeadStore(string member, string body)
    {
        var diagnostics = Analyze($$"""
            module Members Members
              class Holder public
                {{member}}

                func Store public (int:value) → void
                  ! mut
                  {{body}}

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void FieldSelfUpdate_IsNeitherUninitializedNorADeadStore()
    {
        var diagnostics = Analyze("""
            module Members Members
              class Holder public
                field int:Count public

                func Bump public () → void
                  ! mut
                  set Count Count - 1

            """);

        AssertNoDataflowFindings(diagnostics);
    }

    [Fact]
    public void UninitializedLocalInAMethod_IsStillReported()
    {
        var diagnostics = Analyze("""
            module Members Members
              class Holder public
                field int:Count public

                func Sum public () → int
                  !
                  var int:total
                  return total + Count

            """);

        var finding = Assert.Single(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCode.UninitializedVariable);
        Assert.Equal(DiagnosticSeverity.Error, finding.Severity);
        Assert.Contains("'total' is used before initialization", finding.Message);
    }

    [Fact]
    public void DeadLocalStoreInAMethod_IsStillReported()
    {
        var diagnostics = Analyze("""
            module Members Members
              class Holder public
                field int:Count public

                func Store public (int:value) → void
                  ! mut
                  var int:scratch = value
                  set scratch value - 1
                  set Count value

            """);

        var findings = diagnostics
            .Where(diagnostic => diagnostic.Code == DiagnosticCode.DeadStore)
            .ToArray();
        Assert.NotEmpty(findings);
        Assert.All(findings, finding =>
            Assert.Contains("Assignment to 'scratch' is never read", finding.Message));
        Assert.DoesNotContain(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCode.UninitializedVariable);
    }

    private static IReadOnlyList<Diagnostic> Analyze(string source)
    {
        var result = Compiler.Program.Compile(source, "member-storage.calr", new CompilationOptions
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
