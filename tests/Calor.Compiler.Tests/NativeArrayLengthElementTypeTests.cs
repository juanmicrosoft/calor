using Calor.Compiler.Diagnostics;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1944: a native <c>a.Length</c> reaches the array length model only after its receiver binds
/// to an exact CLR array type. Five integral element types had no metadata name, so their
/// <c>.Length</c> stayed an unmodeled field access (Calor0718, Unsupported).
/// </summary>
public sealed class NativeArrayLengthElementTypeTests
{
    public static TheoryData<string> IntegralElementTypes =>
        new() { "sbyte", "byte", "short", "ushort", "int", "uint", "long", "ulong" };

    private static (CompilationResult Result, FunctionVerificationResult Function) Compile(
        string elementType, string postcondition)
    {
        var options = new CompilationOptions
        {
            VerifyContracts = true,
            VerificationTimeoutMs = 5000,
            ContractMode = ContractMode.Debug,
            VerificationCacheOptions = new VerificationCacheOptions { Enabled = false },
        };
        var source = $$"""
            module ArrayElementProbe
              func Probe public ({{elementType}}[]:a | (#.Length > 0)) → int
                !
                => {{postcondition}}
                return 0
            """;
        var result = Program.Compile(source, "case.calr", options);
        return (result, Assert.Single(options.VerificationResults!.Functions));
    }

    private static void AssertLengthModeled(CompilationResult result, FunctionVerificationResult function)
    {
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.ContractVerificationUnsupported);
        Assert.All(function.PreconditionResults,
            r => Assert.NotEqual(ProofStatus.Unsupported, r.EffectiveOutcome.Status));
        Assert.Contains("throw", result.GeneratedCode);
    }

    [SkippableTheory]
    [MemberData(nameof(IntegralElementTypes))]
    public void HoldingLengthPostcondition_IsAssumedWithGuardKept(string elementType)
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        var (result, function) = Compile(elementType, "a.Length >= 1");

        AssertLengthModeled(result, function);
        var post = Assert.Single(function.PostconditionResults).EffectiveOutcome;
        Assert.Equal(ProofStatus.Assumed, post.Status);
        Assert.Contains(Z3Verifier.NullableReferenceModelAssumption, post.Assumptions);
    }

    [SkippableTheory]
    [MemberData(nameof(IntegralElementTypes))]
    public void FalseElementPostcondition_IsRefuted(string elementType)
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        var (result, function) = Compile(elementType, "a[0] > 0");

        AssertLengthModeled(result, function);
        Assert.Equal(ProofStatus.Refuted, Assert.Single(function.PostconditionResults).EffectiveOutcome.Status);
    }
}
