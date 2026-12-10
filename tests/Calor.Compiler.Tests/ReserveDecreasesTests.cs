using Calor.Compiler.Diagnostics;
using Calor.Compiler.Formatting;
using Calor.Compiler.Migration;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// 0.32 window row (#1784, #1793): <c>decreases</c> is reserved. Until the cut-over (#1803)
/// the reservation sits behind the internal <c>ReserveDecreases</c> option, off by default,
/// and an identifier named <c>decreases</c> compiles unchanged. The new form is the escaped
/// identifier <c>@decreases</c>.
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

    private static readonly CompilationOptions Reserved = new() { ReserveDecreases = true };

    [Fact]
    public void ByDefault_AnIdentifierNamedDecreases_CompilesWithNoDiagnostic()
    {
        var result = Program.Compile(OldForm, "m.calr", new CompilationOptions());

        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.ReservedWordDecreases);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void WithTheOption_EveryUnescapedUse_IsRejected()
    {
        var result = Program.Compile(OldForm, "m.calr", Reserved);

        var errors = result.Diagnostics.Where(d => d.Code == DiagnosticCode.ReservedWordDecreases).ToList();
        Assert.All(errors, e => Assert.Equal(DiagnosticSeverity.Error, e.Severity));
        // field, function, parameter, two reads and the local. Compilation stops after
        // lexing, so the interpolation hole is checked separately below.
        Assert.Equal(new[] { 3, 4, 7, 9, 9, 12 }, errors.Select(e => e.Span.Line).ToArray());
    }

    [Fact]
    public void WithTheOption_AnInterpolationHole_IsRejected()
    {
        var result = Program.Compile("""
            module M
              func Run public (int:x) → string
                !
                return "left ${decreases + x}"
            """, "m.calr", Reserved);

        var error = Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.ReservedWordDecreases);
        Assert.Equal(4, error.Span.Line);
    }

    [Fact]
    public void TheEscapedForm_CompilesWithTheOption_AndGeneratesTheSameCSharp()
    {
        var oldResult = Program.Compile(OldForm, "m.calr", new CompilationOptions());
        var newResult = Program.Compile(NewForm, "m.calr", Reserved);

        Assert.False(newResult.HasErrors, string.Join("\n", newResult.Diagnostics));
        Assert.Equal(oldResult.GeneratedCode, newResult.GeneratedCode);
    }

    [Fact]
    public void CalorEmitter_WithTheOption_EscapesDecreases_AndGeneratesTheSameCSharp()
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

        var defaultCalor = new CalorEmitter().Emit(conversion.Ast!);
        var reservedCalor = new CalorEmitter { ReserveDecreases = true }.Emit(conversion.Ast!);

        Assert.DoesNotContain("@decreases", defaultCalor);
        Assert.Contains("int:@decreases", reservedCalor);
        var defaultResult = Program.Compile(defaultCalor, "counter.calr", new CompilationOptions());
        var reservedResult = Program.Compile(reservedCalor, "counter.calr", Reserved);
        Assert.False(defaultResult.HasErrors, string.Join("\n", defaultResult.Diagnostics));
        Assert.False(reservedResult.HasErrors, string.Join("\n", reservedResult.Diagnostics));
        Assert.Equal(defaultResult.GeneratedCode, reservedResult.GeneratedCode);
    }

    [Fact]
    public void CalorFormatter_LeavesEachFormUnchanged()
    {
        var formatter = new CalorFormatter();
        foreach (var source in new[] { OldForm, NewForm })
        {
            var normalized = source.Replace("\r\n", "\n") + "\n";
            var result = formatter.FormatSource(normalized, "m.calr");
            Assert.True(result.Success, string.Join("\n", result.Errors));
            Assert.False(result.UsedConservativeFallback, result.ConservativeFallbackReason);
            Assert.Equal(normalized, result.Formatted);
        }
    }
}
