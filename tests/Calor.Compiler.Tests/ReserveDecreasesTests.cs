using Calor.Compiler.Diagnostics;
using Calor.Compiler.Formatting;
using Calor.Compiler.Migration;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// 0.32 window row (#1784, #1793, cut over in #1803): <c>decreases</c> is reserved. An
/// unescaped identifier named <c>decreases</c> is a Calor0126 error that names the escape;
/// <c>@decreases</c> stays an identifier. <c>calor fix --migrate 0.32</c> still migrates the
/// old form (see <c>BreakingWindowRewriterTests</c>).
/// </summary>
public class ReserveDecreasesTests
{
    private const string OldForm = """
        module M
          class Counter public
            field int:decreases public
          func decreases public (int:value) → int
            !
            return value + 1
          func Twice public (int:decreases) → int
            !
            return decreases + decreases
          func Run public () → string
            !
            let int:decreases = 2
            return "left ${decreases}"
        """;

    private const string NewForm = """
        module M
          class Counter public
            field int:@decreases public
          func @decreases public (int:value) → int
            !
            return value + 1
          func Twice public (int:@decreases) → int
            !
            return @decreases + @decreases
          func Run public () → string
            !
            let int:@decreases = 2
            return "left ${@decreases}"
        """;

    [Fact]
    public void EveryUnescapedUse_IsAnErrorThatNamesTheEscape()
    {
        var result = Program.Compile(OldForm, "m.calr", new CompilationOptions());

        var errors = result.Diagnostics.Where(d => d.Code == DiagnosticCode.ReservedWordDecreases).ToList();
        Assert.All(errors, e => Assert.Equal(DiagnosticSeverity.Error, e.Severity));
        Assert.All(errors, e => Assert.Contains("'@decreases'", e.Message));
        // field, function, parameter, two reads and the local. Compilation stops after
        // lexing, so the interpolation hole is checked separately below.
        Assert.Equal(new[] { 3, 4, 7, 9, 9, 12 }, errors.Select(e => e.Span.Line).ToArray());
    }

    [Fact]
    public void AnInterpolationHole_IsRejected()
    {
        var result = Program.Compile("""
            module M
              func Run public (int:x) → string
                !
                return "left ${decreases + x}"
            """, "m.calr", new CompilationOptions());

        var error = Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.ReservedWordDecreases);
        Assert.Equal(4, error.Span.Line);
    }

    [Fact]
    public void TheEscapedForm_Compiles_AndKeepsTheCSharpName()
    {
        var result = Program.Compile(NewForm, "m.calr", new CompilationOptions());

        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.Contains("int decreases", result.GeneratedCode);
        Assert.DoesNotContain("@decreases", result.GeneratedCode);
    }

    [Fact]
    public void CalorEmitter_EscapesDecreases_AndTheOutputCompiles()
    {
        const string csharp = """
            public class Counter
            {
                public int decreases;
                public int Decrease(int decreases) { var step = decreases - 1; return step; }
                public static int decreases2(Counter c) { return c.Decrease(c.decreases); }
            }
            """;
        var conversion = new CSharpToCalorConverter().Convert(csharp, "counter.cs");
        Assert.NotNull(conversion.Ast);

        var calor = new CalorEmitter().Emit(conversion.Ast!);

        Assert.Contains("int:@decreases", calor);
        var result = Program.Compile(calor, "counter.calr", new CompilationOptions());
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.ReservedWordDecreases);
    }

    [Fact]
    public void CalorFormatter_LeavesTheEscapedFormUnchanged_AndDoesNotRewriteTheOldForm()
    {
        var formatter = new CalorFormatter();
        var normalized = NewForm.Replace("\r\n", "\n") + "\n";
        var result = formatter.FormatSource(normalized, "m.calr");
        Assert.True(result.Success, string.Join("\n", result.Errors));
        Assert.False(result.UsedConservativeFallback, result.ConservativeFallbackReason);
        Assert.Equal(normalized, result.Formatted);

        var old = OldForm.Replace("\r\n", "\n") + "\n";
        var oldResult = formatter.FormatSource(old, "m.calr");
        Assert.True(!oldResult.Success || oldResult.Formatted == old);
    }
}
