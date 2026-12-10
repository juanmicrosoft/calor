using Calor.Compiler.Diagnostics;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// 0.32 window row (#1784, #1793, cut over in #1803): inside a <c>=&gt;</c> postcondition, a
/// bare call to <c>old</c> that binds to no declaration is a Calor0304 error. A call that
/// binds keeps its meaning and reports nothing; <c>old</c> outside <c>=&gt;</c> is untouched.
/// </summary>
public class UnboundOldErrorTests
{
    private static List<Diagnostic> Calor0304(CompilationResult result) =>
        result.Diagnostics.Where(d => d.Code == DiagnosticCode.UnboundOldInPostcondition).ToList();

    [Fact]
    public void UnboundOldInPostcondition_IsOneErrorAtTheCall()
    {
        var source = """
            module M
              func F public (int:x) → int
                !
                => result >= old(x)
                return x
            """;
        var result = Program.Compile(source);

        var error = Assert.Single(Calor0304(result));
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.True(result.HasErrors);
        Assert.Contains("Declare the 'old' you mean, or rename the call.", error.Message);
        Assert.Equal(4, error.Span.Line);
        Assert.StartsWith("old(x)", source.Replace("\r\n", "\n")[error.Span.Start..]);
    }

    [Fact]
    public void OldBoundToAModuleFunction_ReportsNothing_AndCompiles()
    {
        var result = Program.Compile("""
            module M
              func old public (int:x) → int
                !
                return x
              func F public (int:x) → int
                !
                => result >= old(x)
                return x
            """);

        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.Empty(Calor0304(result));
    }

    [Fact]
    public void OldBoundToAMethodOfTheClass_ReportsNothing_AndCompiles()
    {
        var result = Program.Compile("""
            module M
              class C public
                func old public (int:x) → int
                  !
                  return x
                func F public (int:x) → int
                  !
                  => result >= old(x)
                  return x
            """);

        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.Empty(Calor0304(result));
    }

    [Fact]
    public void OldOutsideAPostcondition_IsNotReported()
    {
        var result = Program.Compile("""
            module M
              func F public (int:x) → int
                !
                return old(x)
            """);

        Assert.Empty(Calor0304(result));
    }
}
