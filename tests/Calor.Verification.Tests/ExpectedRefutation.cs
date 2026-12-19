using Calor.Compiler;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using Xunit;

namespace Calor.Verification.Tests;

internal static class ExpectedRefutation
{
    internal static (CompilationResult Compilation, Counterexample Counterexample) Verify(
        string source, string diagnosticCode = DiagnosticCode.PostconditionMayBeViolated)
    {
        Assert.True(Z3ContextFactory.IsAvailable,
            "An expected refutation requires an available solver, not a skipped observation.");
        var result = Program.Compile(source, "expected-refutation.calr", new CompilationOptions
        {
            VerifyContracts = true,
            VerifyRefinements = true,
            ContractMode = ContractMode.Debug,
            ElideProvenGuards = false,
            StatusWriter = TextWriter.Null,
            VerificationCacheOptions = new VerificationCacheOptions { Enabled = false }
        });
        return (result, Verify(result, diagnosticCode));
    }

    internal static Counterexample Verify(CompilationResult result, string diagnosticCode)
    {
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Diagnostics.Errors));
        var refutations = result.Diagnostics.Where(d =>
            d.Verification?.Status == ProofStatus.Refuted &&
            d.Code == diagnosticCode).ToArray();
        Assert.True(refutations.Length == 1,
            $"Expected exactly one refuted contract ({diagnosticCode}); " +
            $"observed {refutations.Length}. " + string.Join(Environment.NewLine, result.Diagnostics));
        return Assert.IsType<Counterexample>(refutations[0].Verification!.Counterexample);
    }
}
