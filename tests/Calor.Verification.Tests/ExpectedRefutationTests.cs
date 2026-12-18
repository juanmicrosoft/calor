using System.Globalization;
using Calor.Compiler.Diagnostics;
using Calor.Verification.Tests.VerifierRuntimeDifferential;
using Xunit;
using Xunit.Sdk;

namespace Calor.Verification.Tests;

public sealed class ExpectedRefutationTests
{
    [Fact]
    public void BuggyBodyHasARefutationAndItsCounterexampleFailsAtRuntime()
    {
        var (compilation, counterexample) = ExpectedRefutation.Verify(
            Source("int", "result > x", ""), DiagnosticCode.PostconditionMayBeViolated);
        var x = int.Parse(Assert.Single(counterexample.Bindings, b => b.Name == "x").Value,
            CultureInfo.InvariantCulture);
        using var runtime = GeneratedRuntime.Compile(
            "ExpectedRefutation_" + Guid.NewGuid().ToString("N"),
            compilation.GeneratedCode, "Refutation");
        var verdict = runtime.InvokeArguments("Broken", [x], out var detail);
        Assert.Equal(RuntimeVerdict.GuardFailed, verdict);
        Assert.Contains("ContractViolationException", detail);
    }

    [Theory]
    [InlineData("int", "result == x", "")]
    [InlineData("int", "result > x", " | (# > 0 && # < 0)")]
    [InlineData("double", "result > x", "")]
    public void ProvenVacuousAndUnsupportedResultsAreNotRefutations(
        string type, string postcondition, string refinement)
    {
        var error = Assert.ThrowsAny<XunitException>(() =>
            ExpectedRefutation.Verify(Source(type, postcondition, refinement)));
        Assert.Contains("Expected exactly one refuted contract", error.Message);
    }

    private static string Source(string type, string postcondition, string refinement) => $$"""
        module Refutation Refutation
          module RefutationModule
            func Broken public ({{type}}:x{{refinement}}) → {{type}}
              !
              => {{postcondition}}
              return x
        """;
}
