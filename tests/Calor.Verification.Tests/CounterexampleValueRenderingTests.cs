using Calor.Compiler;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using Microsoft.Z3;
using Xunit;

namespace Calor.Verification.Tests;

/// <summary>
/// A counterexample value must be a value of the variable's declared type. Z3 prints a
/// bit-vector numeral unsigned, so a negative <c>int</c> used to appear as a number above
/// <c>int.MaxValue</c> and could not be pasted into a test. These need Z3 and fail, not skip,
/// without it.
/// </summary>
public sealed class CounterexampleValueRenderingTests
{
    /// <summary>
    /// Declares <c>x</c> with <paramref name="type"/> through the translator (so the test uses
    /// the width and signedness the verifier gives that type), pins it to
    /// <paramref name="bitPattern"/>, and returns how the model value is rendered.
    /// </summary>
    private static string RenderBinding(string type, string bitPattern)
    {
        using var ctx = Z3ContextFactory.Create();
        var translator = new ContractTranslator(ctx);
        Assert.True(translator.DeclareVariable("x", type));
        var x = Assert.IsAssignableFrom<BitVecExpr>(translator.Variables["x"].Expr);

        using var solver = ctx.MkSolver();
        solver.Assert(ctx.MkEq(x, ctx.MkBV(bitPattern, x.SortSize)));
        Assert.Equal(Status.SATISFIABLE, solver.Check());

        var counterexample = Counterexample.FromModel(solver.Model, translator.Variables);
        var binding = Assert.Single(counterexample.Bindings);
        Assert.Equal("x", binding.Name);
        return binding.Value;
    }

    [Theory]
    // The value reported from W5B-001-shipping-quote: 3221291026 is not an int.
    [InlineData("int", "3221291026", "-1073676270")]
    [InlineData("int", "4294967295", "-1")]
    [InlineData("int", "2147483648", "-2147483648")]
    [InlineData("int", "2147483647", "2147483647")]
    [InlineData("i32", "4294967291", "-5")]
    [InlineData("long", "18446744068709551616", "-5000000000")]
    [InlineData("long", "9223372036854775808", "-9223372036854775808")]
    [InlineData("long", "9223372036854775807", "9223372036854775807")]
    [InlineData("i64", "18446744073709551615", "-1")]
    [InlineData("short", "65535", "-1")]
    [InlineData("short", "32768", "-32768")]
    [InlineData("sbyte", "128", "-128")]
    [InlineData("sbyte", "127", "127")]
    public void SignedIntegerBinding_PrintsTheSignedValue(string type, string bitPattern, string expected)
    {
        Assert.Equal(expected, RenderBinding(type, bitPattern));
    }

    [Theory]
    [InlineData("uint", "4000000000")]
    [InlineData("u32", "2147483648")]
    [InlineData("ulong", "18446744073709551615")]
    [InlineData("ushort", "65535")]
    [InlineData("byte", "200")]
    public void UnsignedIntegerBinding_PrintsTheUnsignedValue(string type, string value)
    {
        Assert.Equal(value, RenderBinding(type, value));
    }

    [Fact]
    public void NumeralWhoseWidthDoesNotMatchTheType_KeepsTheSolverText()
    {
        using var ctx = Z3ContextFactory.Create();
        var allOnes32 = ctx.MkBV("4294967295", 32);

        // A 32-bit numeral is not reinterpreted at another type's width, and a type that is
        // not a modeled integer is left alone.
        Assert.Equal("4294967295", Counterexample.FormatValue(allOnes32, "long"));
        Assert.Equal("4294967295", Counterexample.FormatValue(allOnes32, "Order"));
        Assert.Equal("-1", Counterexample.FormatValue(allOnes32, "int"));
    }

    [Fact]
    public void BoolBinding_IsUnchanged()
    {
        using var ctx = Z3ContextFactory.Create();
        Assert.Equal("true", Counterexample.FormatValue(ctx.MkTrue(), "bool"));
        Assert.Equal("false", Counterexample.FormatValue(ctx.MkFalse(), "bool"));
    }

    [Theory]
    [InlineData("int", "-5")]
    [InlineData("long", "-5000000000")]
    [InlineData("sbyte", "-3")]
    [InlineData("uint", "4000000000")]
    [InlineData("byte", "200")]
    public void ViolatedPostcondition_ReportsAnInputOfTheDeclaredType(string type, string value)
    {
        // The postcondition fails at exactly one input, so the counterexample is determined.
        var source = $"""
            module Test
              func Bad public ({type}:x) → {type}
                !
                => x != {value}
                return x
            """;

        // No cache: a warm entry would replay stored text instead of rendering the model.
        var result = Program.Compile(source, "test.calr", new CompilationOptions
        {
            VerifyContracts = true,
            VerificationCacheOptions = VerificationCacheOptions.Disabled
        });

        var finding = Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.PostconditionMayBeViolated);
        Assert.Contains($"Counterexample: x={value}", finding.Message);
        var binding = Assert.Single(finding.Verification!.Counterexample!.Bindings, b => b.Name == "x");
        Assert.Equal(value, binding.Value);
        Assert.DoesNotContain(finding.Verification.Counterexample.Bindings, b => b.Name == "result");
    }
}
