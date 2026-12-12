using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Obligations;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1943: a native BCL <c>.Length</c> in a proof obligation is a signed <c>int</c> whose
/// translator records <c>length &lt;= int.MaxValue</c> as a binding constraint. The obligation
/// solver must assert those constraints like the contract and implication paths do. A holding
/// predicate stays <c>Assumed</c> (the string and reference-model demotions keep the runtime
/// check); a false one must still be refuted.
/// </summary>
public sealed class BclLengthObligationTests
{
    private static (CompilationResult Result, Obligation Proof) CompileProof(string source)
    {
        var options = new CompilationOptions
        {
            VerifyContracts = true,
            VerifyRefinements = true,
            VerificationTimeoutMs = 5000,
            ContractMode = ContractMode.Debug,
            VerificationCacheOptions = new VerificationCacheOptions { Enabled = false },
        };
        var result = Program.Compile(source, "case.calr", options);
        var proof = Assert.Single(options.ObligationResults!.Obligations,
            o => o.Kind == ObligationKind.ProofObligation);
        return (result, proof);
    }

    private static string Probe(string parameter, string predicate) => $$"""
        module LengthProbe
          func Probe private ({{parameter}}) → int
            proof {{predicate}}
            return 0
        """;

    [SkippableFact]
    public void ArrayLengthNonNegative_IsAssumedNotRefuted()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        var (result, proof) = CompileProof(Probe("int[]:a", "a.Length >= 0"));

        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        Assert.Equal(ProofStatus.Assumed, proof.Outcome!.Status);
        Assert.Contains(Z3Verifier.NullableReferenceModelAssumption, proof.Outcome.Assumptions);
        Assert.NotEqual(ObligationStatus.Discharged, proof.Status);
        Assert.Contains("if (!(", result.GeneratedCode);
    }

    [SkippableFact]
    public void StringLengthNonNegative_IsAssumedNotTimeout()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        var (result, proof) = CompileProof(Probe("string:s", "s.Length >= 0"));

        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        Assert.Equal(ProofStatus.Assumed, proof.Outcome!.Status);
        Assert.Contains(Z3Verifier.StringModelAssumption, proof.Outcome.Assumptions);
        Assert.NotEqual(ObligationStatus.Discharged, proof.Status);
        Assert.Contains("if (!(", result.GeneratedCode);
    }

    [SkippableTheory]
    [InlineData("int[]:a", "a.Length > 0")]
    [InlineData("string:s", "s.Length > 0")]
    public void FalseLengthPredicate_IsRefuted(string parameter, string predicate)
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        var (result, proof) = CompileProof(Probe(parameter, predicate));

        Assert.Equal(ObligationStatus.Failed, proof.Status);
        Assert.True(result.HasErrors);
    }

    [SkippableFact]
    public void LengthBoundCreatedByAPathFact_IsAsserted()
    {
        // `n >= 0` follows only from the guard `a.Length == n` and the bound the translator
        // records while translating that guard, after the solver was constructed.
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        var (_, proof) = CompileProof("""
            module LengthProbe
              func Probe private (int[]:a, int:n) → int
                if a.Length == n
                  proof n >= 0
                return 0
            """);

        Assert.Equal(ProofStatus.Assumed, proof.Outcome!.Status);
        Assert.NotEqual(ObligationStatus.Discharged, proof.Status);
    }
}
