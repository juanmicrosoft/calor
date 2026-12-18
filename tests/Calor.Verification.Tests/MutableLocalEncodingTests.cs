using System.Globalization;
using Calor.Compiler;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using Calor.Verification.Tests.VerifierRuntimeDifferential;
using Xunit;

namespace Calor.Verification.Tests;

public sealed class MutableLocalEncodingTests
{
    private const string Accumulator = """
        var int:total = x
        set total total + 1
        set total total + 2
        return total
        """;
    private const string BranchAccumulator = """
        var int:total = x
        if x > 0
          set total total + 1
        set total total + 2
        return total
        """;
    private const string BranchPostcondition =
        "(x > 0 && result == x + 3) || (x <= 0 && result == x + 2)";

    [Theory]
    [InlineData(ContractMode.Debug)]
    [InlineData(ContractMode.Release)]
    public void AccumulatorProofIsHeldAndMatchesIndependentClrArithmetic(ContractMode mode)
    {
        var result = Compile(Source(Accumulator), mode);
        var proof = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.PostconditionProven)
            .Verification!;
        Assert.Equal(ProofStatus.Proven, proof.Status);
        Assert.True(proof.ElisionHeld);
        Assert.Equal(ProofModelRegistry.ScalarSsa, Assert.Single(proof.ModelDependencies).Form);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
        Assert.DoesNotContain("// PROVEN: Postcondition", result.GeneratedCode);
        using var runtime = Runtime(result);
        foreach (var x in new[] { int.MinValue, -1, 0, 1, int.MaxValue - 3, int.MaxValue })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out var detail, out var value));
            Assert.Null(detail);
            Assert.Equal(unchecked(x + 3), Assert.IsType<int>(value));
        }
    }

    [Fact]
    public void BooleanVersionsKeepTheirDeclaredSortAndMatchClr()
    {
        var result = Compile(Source("""
            var bool:flipped = x > 0
            set flipped !flipped
            return flipped
            """, "bool", "result == (x <= 0)"));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        foreach (var x in new[] { -1, 0, 1 })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _, out var value));
            Assert.Equal(x <= 0, Assert.IsType<bool>(value));
        }
    }

    [Fact]
    public void ImmutableSnapshotKeepsTheOldMutableVersion()
    {
        var result = Compile(Source("""
            var int:total = x
            let int:snapshot = total
            set total total + 1
            return snapshot
            """, postcondition: "result == x"));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [int.MaxValue], out _, out var value));
        Assert.Equal(int.MaxValue, Assert.IsType<int>(value));
    }

    [Fact]
    public void BuggyAccumulatorIsRefutedAtAnExecutableCounterexample()
    {
        var (result, model) = ExpectedRefutation.Verify(
            Source(Accumulator.Replace("total + 2", "total + 4", StringComparison.Ordinal)));
        var x = int.Parse(Assert.Single(model.Bindings, binding => binding.Name == "x").Value,
            CultureInfo.InvariantCulture);
        Assert.NotEqual(unchecked(x + 3), unchecked(unchecked(x + 1) + 4));
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [x], out var detail));
        Assert.Contains("ContractViolationException", detail);
    }

    [Theory]
    [InlineData("var int:total = 0\nwhile total < x\n  set total total + 1\nreturn total", "int")]
    [InlineData("var long:total = x\nreturn total", "long")]
    public void UnimplementedLoopsAndConversionsRemainUnsupported(string body, string output)
    {
        var result = Compile(Source(body, output, "result == x"));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Verification?.Status == ProofStatus.Unsupported);
        Assert.DoesNotContain(result.Diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCode.PostconditionProven);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    [Theory]
    [InlineData(ContractMode.Debug)]
    [InlineData(ContractMode.Release)]
    public void ParameterPostconditionsUseExitVersionsRatherThanEntryValues(ContractMode mode)
    {
        var result = Compile(Source("""
            set x x + 1
            return x
            """, postcondition: "result == x"), mode);
        Assert.Contains(result.Diagnostics,
            diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        foreach (var x in new[] { int.MinValue, -1, 0, 1, int.MaxValue })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _, out var value));
            Assert.Equal(unchecked(x + 1), Assert.IsType<int>(value));
        }
    }

    [Fact]
    public void TheExitStateModelKeepsItsHoldEvenWhenAWriteIsUnreachable()
    {
        var result = Compile(Source("return x\nset x 0", postcondition: "x == x"));
        Assert.Contains(result.Diagnostics,
            diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        Assert.Contains("ContractViolationException", result.GeneratedCode);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [3], out _, out var value));
        Assert.Equal(3, Assert.IsType<int>(value));
    }

    [Theory]
    [InlineData("set x 0\nreturn")]
    [InlineData("if x > 0\n  set x 1\n  return\nset x 0")]
    public void VoidReturnsAndFallthroughCheckTheActualNormalExit(string body)
    {
        var result = Compile(Source(body, "void", "x == 0 || x == 1"));
        Assert.Contains(result.Diagnostics,
            diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        foreach (var x in new[] { int.MinValue, -1, 0, 1, int.MaxValue })
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _));
    }

    [Fact]
    public void EntryValuesCannotBeReusedForTheExitPostcondition()
    {
        var source = Source("let int:entry = x\nset x x + 1\nreturn entry", postcondition: "result == x");
        var (result, model) = ExpectedRefutation.Verify(source);
        var x = int.Parse(Assert.Single(model.Bindings, binding => binding.Name == "x").Value,
            CultureInfo.InvariantCulture);
        Assert.NotEqual(x, unchecked(x + 1));
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [x], out _));
    }

    [Fact]
    public void RefinedParameterWritesWaitForAssignmentRecheckModeling()
    {
        var source = Source("set x 1\nreturn x", postcondition: "result == x")
            .Replace("(int:x)", "(int:x | (# >= 0))", StringComparison.Ordinal);
        var result = Compile(source);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Verification is
            { Status: ProofStatus.Unsupported, Reason: not null } proof
            && proof.Reason.Contains("assignment-refinement", StringComparison.Ordinal));
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [0], out _, out var value));
        Assert.Equal(1, Assert.IsType<int>(value));
    }

    [Fact]
    public void BooleanParameterWritesPreserveTheirSortAtExit()
    {
        var source = Source("set x !x\nreturn x", "bool", "result == x")
            .Replace("(int:x)", "(bool:x)", StringComparison.Ordinal);
        var result = Compile(source);
        Assert.Contains(result.Diagnostics,
            diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        foreach (var x in new[] { false, true })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _, out var value));
            Assert.Equal(!x, Assert.IsType<bool>(value));
        }
    }

    [Fact]
    public void ParameterSnapshotsRetainTheEntryVersionAcrossBranchWrites()
    {
        var result = Compile(Source("""
            let int:entry = x
            if x > 0
              set x x + 1
            else
              set x x - 1
            return entry
            """, postcondition: "(x - result == 1) || (result - x == 1)"));
        Assert.Contains(result.Diagnostics,
            diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        foreach (var x in new[] { int.MinValue, -1, 0, 1, int.MaxValue })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _, out var value));
            Assert.Equal(x, Assert.IsType<int>(value));
        }
    }

    [Fact]
    public void AFalseVoidPostconditionIsRefutedAtTheEarlyReturn()
    {
        var (result, model) = ExpectedRefutation.Verify(Source(
            "if x > 0\n  set x 1\n  return\nset x 0", "void", "x == 0"));
        var x = int.Parse(Assert.Single(model.Bindings, binding => binding.Name == "x").Value,
            CultureInfo.InvariantCulture);
        Assert.True(x > 0);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [x], out _));
    }

    [Fact]
    public void CheckedParameterWritesKeepTheirOverflowAssumptionAndRuntimeThrow()
    {
        var result = Compile(Source("set x x + 1\nreturn x", postcondition: "result == x")
            .Replace("overflow unchecked", "overflow checked", StringComparison.Ordinal));
        var proof = Assert.Single(result.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCode.ContractVerificationAssumed).Verification!;
        Assert.Contains(Z3Verifier.CheckedArithmeticAssumption, proof.Assumptions);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [0], out _, out var value));
        Assert.Equal(1, Assert.IsType<int>(value));
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [int.MaxValue], out var detail));
        Assert.Contains("OverflowException", detail);
    }

    [Fact]
    public void RefParametersCannotReuseAValueParameterProofFromTheWarmCache()
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-parameter-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var source = Source("set x 1\nreturn x", postcondition: "result == x");
            foreach (var _ in new[] { 0, 1 })
                Assert.Contains(Compile(source, cacheDirectory: directory).Diagnostics,
                    diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
            var byRef = Compile(source.Replace("(int:x)", "(ref int:x)", StringComparison.Ordinal)
                .Replace("\n      !\n", "\n      ! mut\n", StringComparison.Ordinal),
                cacheDirectory: directory);
            Assert.Contains(byRef.Diagnostics, diagnostic => diagnostic.Verification?.Status == ProofStatus.Unsupported);
            Assert.Contains("ContractViolationException", byRef.GeneratedCode);
            var edited = Compile(source.Replace("return x", "return 2", StringComparison.Ordinal),
                cacheDirectory: directory);
            Assert.Contains(edited.Diagnostics, diagnostic => diagnostic.Verification?.Status == ProofStatus.Refuted);
            using var runtime = Runtime(edited);
            Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [0], out _));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ExitStateCounterexampleOnlyReportsReplayableInputsOnColdAndWarmReads()
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-exit-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var source = Source("set x 1\nreturn 7", postcondition: "result == 0");
            for (var pass = 0; pass < 2; pass++)
            {
                var result = Compile(source, cacheDirectory: directory);
                var diagnostic = Assert.Single(result.Diagnostics,
                    d => d.Verification?.Status == ProofStatus.Refuted);
                var model = Assert.IsType<Counterexample>(diagnostic.Verification!.Counterexample);
                var input = Assert.Single(model.Bindings);
                Assert.Equal("x", input.Name);
                Assert.DoesNotContain("result=", diagnostic.Message);
                using var runtime = Runtime(result);
                var x = int.Parse(input.Value, CultureInfo.InvariantCulture);
                Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [x], out _));
                Assert.NotEmpty(Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ExitStateDivisionDoesNotUseEntryStateExceptionalPathConstraints()
    {
        var result = Compile(Source("set x 0\nreturn 1", postcondition: "result == 1 / x"));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Verification?.Status == ProofStatus.Unsupported);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [1], out var detail));
        Assert.Contains("DivideByZeroException", detail);
    }

    [Theory]
    [InlineData(ContractMode.Debug)]
    [InlineData(ContractMode.Release)]
    public void BranchExitVersionsReachTheSharedContinuation(ContractMode mode)
    {
        var result = Compile(Source(BranchAccumulator, postcondition: BranchPostcondition), mode);
        Assert.Contains(result.Diagnostics,
            diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        Assert.Contains("ContractViolationException", result.GeneratedCode);
        using var runtime = Runtime(result);
        foreach (var x in new[] { int.MinValue, -1, 0, 1, int.MaxValue })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _, out var value));
            Assert.Equal(unchecked(x + (x > 0 ? 3 : 2)), Assert.IsType<int>(value));
        }
    }

    [Fact]
    public void ElseIfWritesAndBranchLocalsKeepTheirOwnScopes()
    {
        var result = Compile(Source("""
            var int:total = x
            if x > 0
              let int:adjustment = 1
              set total total + adjustment
            else if x < 0
              let int:adjustment = 1
              set total total - adjustment
            else
              set total 7
            set total total + 2
            return total
            """, postcondition:
            "(x > 0 && result == x + 3) || (x < 0 && result == x + 1) || (x == 0 && result == 9)"));
        Assert.Contains(result.Diagnostics,
            diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        foreach (var x in new[] { int.MinValue, -1, 0, 1, int.MaxValue })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _, out var value));
            Assert.Equal(x == 0 ? 9 : unchecked(x + (x > 0 ? 3 : 1)), Assert.IsType<int>(value));
        }
    }

    [Fact]
    public void ImmutableSnapshotIsNotReboundAtTheBranchJoin()
    {
        var result = Compile(Source("""
            var int:total = x
            let int:snapshot = total
            if x > 0
              set total total + 1
            return snapshot
            """, postcondition: "result == x"));
        Assert.Contains(result.Diagnostics,
            diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [int.MaxValue], out _, out var value));
        Assert.Equal(int.MaxValue, Assert.IsType<int>(value));
    }

    [Fact]
    public void ReusingThePreBranchStateWouldGiveAnExecutableFalseProof()
    {
        var (result, model) = ExpectedRefutation.Verify(
            Source(BranchAccumulator, postcondition: "result == x + 2"));
        var x = int.Parse(Assert.Single(model.Bindings, binding => binding.Name == "x").Value,
            CultureInfo.InvariantCulture);
        Assert.True(x > 0);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [x], out var detail));
        Assert.Contains("ContractViolationException", detail);
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(14, false)]
    public void DistinctBranchStatesHaveAnExplicitEncodingBudget(int branches, bool fits)
    {
        var body = "var int:total = x\n" + string.Join("\n", Enumerable.Range(0, branches).Select(index =>
            $"if (x & {1 << index}) != 0\n  set total total + 1")) + "\nreturn total";
        var result = Compile(Source(body, postcondition: "result == result"));
        var outcome = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Verification != null).Verification!;
        Assert.Equal(fits ? ProofStatus.Proven : ProofStatus.Unsupported, outcome.Status);
        if (fits)
            Assert.True(outcome.ElisionHeld);
        else
            Assert.Contains("state budget", outcome.Reason);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    [Fact]
    public void BranchAssignmentEditInvalidatesAColdAndWarmHeldProof()
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-branch-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var source = Source(BranchAccumulator, postcondition: BranchPostcondition);
            foreach (var _ in new[] { 0, 1 })
            {
                var result = Compile(source, cacheDirectory: directory);
                Assert.Contains(result.Diagnostics,
                    diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
                Assert.Contains("ContractViolationException", result.GeneratedCode);
            }
            var edited = Compile(source.Replace("total + 1", "total + 4", StringComparison.Ordinal),
                cacheDirectory: directory);
            Assert.Contains(edited.Diagnostics,
                diagnostic => diagnostic.Verification?.Status == ProofStatus.Refuted);
            Assert.Contains("ContractViolationException", edited.GeneratedCode);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AssignmentDivisionRetainsItsExceptionalPathAssumption()
    {
        var result = Compile(Source("""
            var int:total = 0
            set total x / x
            return total
            """, postcondition: "result == 1"));
        var outcome = Assert.Single(result.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCode.ContractVerificationAssumed).Verification!;
        Assert.Equal(ProofStatus.Assumed, outcome.Status);
        Assert.Contains(Z3Verifier.ExceptionalPathDivisionAssumption, outcome.Assumptions);
        Assert.Equal(ProofModelRegistry.ScalarSsa, Assert.Single(outcome.ModelDependencies).Form);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    [Fact]
    public void CheckedAccumulatorStaysAssumedAndThrowsOnClrOverflow()
    {
        var result = Compile(Source(Accumulator).Replace(
            "overflow unchecked", "overflow checked", StringComparison.Ordinal));
        var outcome = Assert.Single(result.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCode.ContractVerificationAssumed).Verification!;
        Assert.Equal(ProofStatus.Assumed, outcome.Status);
        Assert.Contains(Z3Verifier.CheckedArithmeticAssumption, outcome.Assumptions);
        Assert.False(outcome.CanElideGuard);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [0], out _, out var value));
        Assert.Equal(3, Assert.IsType<int>(value));
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [int.MaxValue], out var detail));
        Assert.Contains("OverflowException", detail);
    }

    [Fact]
    public void ColdWarmAndEditedBodiesCannotLoseTheHoldOrReuseTheOldProof()
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-mutable-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var source = Source(Accumulator);
            foreach (var _ in new[] { 0, 1 })
            {
                var result = Compile(source, cacheDirectory: directory);
                Assert.Contains(result.Diagnostics, diagnostic =>
                    diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
                Assert.Contains("ContractViolationException", result.GeneratedCode);
            }
            Assert.NotEmpty(Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories));
            var edited = Compile(
                source.Replace("total + 2", "total + 5", StringComparison.Ordinal),
                cacheDirectory: directory);
            Assert.Contains(edited.Diagnostics, diagnostic =>
                diagnostic.Code == DiagnosticCode.PostconditionMayBeViolated
                && diagnostic.Verification?.Status == ProofStatus.Refuted);
            Assert.Contains("ContractViolationException", edited.GeneratedCode);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static GeneratedRuntime Runtime(CompilationResult result) => GeneratedRuntime.Compile(
        "MutableLocal_" + Guid.NewGuid().ToString("N"), result.GeneratedCode, "MutableLocal");

    private static CompilationResult Compile(
        string source, ContractMode mode = ContractMode.Debug, string? cacheDirectory = null)
    {
        var result = Program.Compile(source, "mutable.calr", new CompilationOptions
        {
            VerifyContracts = true,
            VerifyRefinements = true,
            ContractMode = mode,
            StatusWriter = TextWriter.Null,
            VerificationCacheOptions = new VerificationCacheOptions
            {
                Enabled = cacheDirectory != null,
                ProjectDirectory = cacheDirectory
            }
        });
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics.Errors.Select(error => error.Message)));
        return result;
    }

    private static string Source(
        string body, string output = "int", string postcondition = "result == x + 3") => $$"""
        module MutableLocal MutableLocal overflow unchecked
          module MutableLocalModule
            func Compute public (int:x) → {{output}}
              !
              => {{postcondition}}
              {{body.Replace("\n", "\n      ", StringComparison.Ordinal)}}
        """;
}
