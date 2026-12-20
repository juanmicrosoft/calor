using System.Globalization;
using Calor.Compiler;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Obligations;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using Calor.Verification.Tests.VerifierRuntimeDifferential;
using Xunit;

namespace Calor.Verification.Tests;

public sealed class MutableLocalEncodingTests
{
    private static string ProofSource(string body) => $$"""
        module MutableLocal MutableLocal overflow unchecked
          module MutableLocalModule
            func Compute public (int:x) → void
              !
              {{body.Replace("\n", "\n      ", StringComparison.Ordinal)}}
        """;

    [Fact]
    public void ProofUsesTheLiveVersionAcrossColdWarmAndEditedCompiles()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var (increment, hits) in new[] { (1, 0), (1, 1), (2, 1), (2, 1) })
            {
                var source = ProofSource($$"""
                    var int:m = x
                    set m m + {{increment}}
                    proof m == x + 1
                    set m x + 1
                    """) + """

                        func ContractTwin public (int:x) → int
                          !
                          => result == x + 1
                          var int:m = x
                          set m m + 1
                          return m
                    """;
                var options = new CompilationOptions
                {
                    VerifyContracts = true, VerifyRefinements = true, ElideProvenGuards = true, Verbose = true,
                    ObligationPolicy = ObligationPolicy.Permissive, StatusWriter = TextWriter.Null,
                    VerificationCacheOptions = new() { Enabled = true, CacheDirectory = directory.FullName }
                };
                var result = Program.Compile(source, "twins.calr", options);
                Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
                Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats
                    && d.Message.Contains($"Verification cache: {hits} hits", StringComparison.Ordinal));
                var post = Assert.Single(options.VerificationResults!.Functions.SelectMany(f => f.PostconditionResults));
                AssertHeld(post.EffectiveOutcome);
                Assert.Contains(directory.GetFiles("*.json", SearchOption.AllDirectories),
                    file => File.ReadAllText(file.FullName).Contains(ProofModelRegistry.ScalarSsa));
                Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
                Assert.Contains("Proof obligation [", result.GeneratedCode);
                using var runtime = Runtime(result);
                if (increment == 1)
                {
                    var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.ProofObligationDischarged);
                    AssertHeld(diagnostic.Verification!);
                    Assert.Contains("proven (elision held)", diagnostic.Message);
                    foreach (var x in new[] { int.MinValue, -1, 0, int.MaxValue })
                        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _));
                }

                else
                {
                    var model = ExpectedRefutation.Verify(result, DiagnosticCode.ProofObligationFailed);
                    var input = Assert.Single(model.Bindings);
                    Assert.Equal("x", input.Name);
                    var x = int.Parse(input.Value, CultureInfo.InvariantCulture);
                    Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [x], out var detail));
                    Assert.Contains("Proof obligation", detail);
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static void AssertHeld(ProofOutcome outcome)
        {
            Assert.Equal(ProofStatus.Proven, outcome.Status);
            Assert.False(outcome.IsVacuous);
            Assert.True(outcome.ElisionHeld);
            Assert.Equal(ProofModelRegistry.ScalarSsa, Assert.Single(outcome.ModelDependencies).Form);
        }
    }

    [Fact]
    public void CheckedPrefixCannotProveByIgnoringOverflow()
    {
        var source = ProofSource("""
            var int:m = x
            set m m + 1
            proof m > x
            """).Replace("overflow unchecked", "overflow checked", StringComparison.Ordinal);
        var result = Compile(source);
        var outcome = Assert.Single(result.Diagnostics, d => d.Verification?.Status == ProofStatus.Assumed).Verification!;
        Assert.Contains(Z3Verifier.CheckedArithmeticAssumption, outcome.Assumptions);
        Assert.Contains("Proof obligation [", result.GeneratedCode);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [int.MaxValue], out var detail));
        Assert.Contains("OverflowException", detail);
    }

    [Fact]
    public void ProofJoinsBooleanAndIntegerVersionsBeforeLaterWrites()
    {
        var result = Compile(ProofSource("""
            var int:m = x
            var bool:positive = x > 0
            if positive
              set m m + 1
            else
              set m m - 1
            set positive !positive
            proof (positive && m == x - 1) || (!positive && m == x + 1)
            set m 0
            """));
        Assert.Contains(result.Diagnostics, d => d.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        foreach (var x in new[] { int.MinValue, -1, 0, 1, int.MaxValue })
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _));
    }

    [Theory]
    [InlineData("set m m / x")]
    [InlineData("while m > 0\n  set m m - 1")]
    [InlineData("if x == 0\n  return")]
    public void PartialPrefixesDoNotProveEvenAnIdentity(string prefix)
    {
        var result = Compile(ProofSource($"var int:m = x\n{prefix}\nproof m == m"));
        Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCode.ObligationUnsupported);
        Assert.Contains("Proof obligation [", result.GeneratedCode);
    }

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

    [Theory]
    [InlineData(ContractMode.Debug, "x == 0")]
    [InlineData(ContractMode.Release, "x == 0")]
    [InlineData(ContractMode.Debug, "result == x && x == 0")]
    [InlineData(ContractMode.Release, "result == x && x == 0")]
    public void RefinedExitReadsUseOnlySuccessfulWrites(ContractMode mode, string goal)
    {
        var source = Refined("if x > 1\n  set x -1\nelse if x == 1\n  set x 0\nreturn 0", goal);
        var result = Compile(source, mode);
        Assert.Contains(result.Diagnostics, d => d.Verification is
            { Status: ProofStatus.Proven, ElisionHeld: true, IsVacuous: false });
        Assert.Contains("__refinementCandidate", result.GeneratedCode);
        Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
        using var runtime = Runtime(result);
        foreach (var x in new[] { 0, 1 })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _, out var value));
            Assert.Equal(0, value);
        }
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [2], out var error));
        Assert.Contains("Value violates inline refinement", error);

        var broken = Compile(source.Replace("set x 0", "set x 2", StringComparison.Ordinal), mode);
        var model = ExpectedRefutation.Verify(broken, DiagnosticCode.PostconditionMayBeViolated);
        Assert.Equal("1", Assert.Single(model.Bindings).Value);
        using var failing = Runtime(broken);
        Assert.Equal(RuntimeVerdict.GuardFailed, failing.InvokeArguments("Compute", [1], out _));
    }

    [Theory]
    [InlineData(ContractMode.Debug)]
    [InlineData(ContractMode.Release)]
    public void RefinedBooleanExitCannotReuseEntryEquality(ContractMode mode)
    {
        const string parameters = "bool:y, bool:x | (# == y)";
        const string body = "let bool:entry = x\nset y !y\nset x y\nreturn entry";
        var result = Compile(Refined(body, "result != x", parameters, "bool"), mode);
        Assert.Contains(result.Diagnostics, d => d.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        Assert.Contains("__refinementCandidate", result.GeneratedCode);
        Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
        using var runtime = Runtime(result);
        var broken = Compile(Refined(body, "result == x", parameters, "bool"), mode);
        ExpectedRefutation.Verify(broken, DiagnosticCode.PostconditionMayBeViolated);
        using var failing = Runtime(broken);
        foreach (var x in new[] { false, true })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x, x], out _, out var value));
            Assert.Equal(x, value);
            Assert.Equal(RuntimeVerdict.GuardFailed, failing.InvokeArguments("Compute", [x, x], out _));
        }
    }

    private static string Refined(string body, string goal, string parameters = "int:x | (# >= 0)",
        string output = "int") => Source(body, output, goal)
        .Replace("(int:x)", $"({parameters})", StringComparison.Ordinal);

    [Fact]
    public void RechecksFilterOnlyTheTakenBranchAndKeepBothGuards()
    {
        var result = Compile(Refined("if x > 0\n  set x -1\nreturn x", "result == 0"));
        Assert.Contains(result.Diagnostics, d => d.Verification is
            { Status: ProofStatus.Proven, ElisionHeld: true, IsVacuous: false });
        Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
        Assert.Contains("__refinementCandidate", result.GeneratedCode);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [0], out _, out var value));
        Assert.Equal(0, value);
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [1], out var error));
        Assert.Contains("ArgumentOutOfRangeException: Value violates inline refinement", error);
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [-1], out var entry));
        Assert.Contains("Violation of inline refinement", entry);
    }

    [Fact]
    public void RecheckRefutationReachesThePostcondition()
    {
        var (result, model) = ExpectedRefutation.Verify(
            Refined("if x > 1\n  set x -1\nreturn x", "result == 0"));
        Assert.Equal("1", Assert.Single(model.Bindings, b => b.Name == "x").Value);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [1], out var detail));
        Assert.Contains("ContractViolationException", detail);
    }

    [Theory]
    [InlineData("if x >= 0\n  set x -1\nreturn x", "result == 0", true)]
    [InlineData("if x >= 0\n  set x -1\nset x 0\nreturn x", "x == 0", true)]
    [InlineData("set x 0\nreturn x", "result == x / 2", false)]
    [InlineData("while x > 0\n  set x 0\nreturn x", "x == 0", false)]
    [InlineData("set x x / 2\nreturn x", "result >= 0", true)]
    public void RefinedReturnRefusesMissingNormalPathsAndUnmodeledClaims(string body, string goal, bool writeGuard)
    {
        var result = Compile(Refined(body, goal));
        Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCode.ContractVerificationUnsupported);
        Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
        Assert.Equal(writeGuard, result.GeneratedCode.Contains("__refinementCandidate", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("int:y")]
    [InlineData("int:y | (# >= 0)")]
    public void RefinedExitDoesNotReassertTheEntryPredicateAfterPeerWrites(string peer)
    {
        var source = Refined("set x y\nset y 1\nreturn 0", "x >= y", $"{peer}, int:x | (# >= y)");
        var (broken, model) = ExpectedRefutation.Verify(source);
        var y = int.Parse(Assert.Single(model.Bindings, b => b.Name == "y").Value, CultureInfo.InvariantCulture);
        var x = int.Parse(Assert.Single(model.Bindings, b => b.Name == "x").Value, CultureInfo.InvariantCulture);
        Assert.True(x >= y && y < 1);
        using var runtime = Runtime(broken);
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [y, x], out _));
    }

    [Theory]
    [InlineData(ContractMode.Debug, "x != y")]
    [InlineData(ContractMode.Release, "result == x && x != y")]
    public void PeerExitUsesTheLastWriteWithoutRecheckingTheOtherParameter(ContractMode mode, string goal)
    {
        var source = Refined("set y !y\nset x y\nset y !x\nreturn x", goal, "bool:y, bool:x | (# == y)", "bool");
        var result = Compile(source, mode);
        Assert.Contains(result.Diagnostics, d => d.Verification is
            { Status: ProofStatus.Proven, ElisionHeld: true, IsVacuous: false });
        Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
        Assert.Contains("__refinementCandidate", result.GeneratedCode);
        using var runtime = Runtime(result);
        foreach (var input in new[] { false, true })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [input, input], out _, out var value));
            Assert.Equal(!input, value);
        }
        var broken = Compile(source.Replace("set y !x", "set y x", StringComparison.Ordinal), mode);
        var model = ExpectedRefutation.Verify(broken, DiagnosticCode.PostconditionMayBeViolated);
        var y = bool.Parse(Assert.Single(model.Bindings, b => b.Name == "y").Value);
        var x = bool.Parse(Assert.Single(model.Bindings, b => b.Name == "x").Value);
        Assert.Equal(y, x);
        using var failing = Runtime(broken);
        Assert.Equal(RuntimeVerdict.GuardFailed, failing.InvokeArguments("Compute", [y, x], out _));
    }

    [Theory]
    [InlineData(ContractMode.Debug, 1)]
    [InlineData(ContractMode.Release, 0)]
    public void RefinedVoidExitsCheckBothEarlyReturnAndFallthrough(ContractMode mode, int witness)
    {
        CompilationResult Check(int early, int fallthrough) => Compile(Refined(
            $"if x > 1\n  set x -1\nif x == 1\n  set x {early}\n  return\nset x {fallthrough}",
            "x == 0", output: "void"), mode);
        var result = Check(0, 0);
        Assert.Contains(result.Diagnostics, d => d.Verification is
            { Status: ProofStatus.Proven, ElisionHeld: true, IsVacuous: false });
        Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
        Assert.Contains("__refinementCandidate", result.GeneratedCode);
        using var runtime = Runtime(result);
        foreach (var x in new[] { 0, 1 })
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _));
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [2], out var error));
        Assert.Contains("Value violates inline refinement", error);

        var broken = witness == 1 ? Check(1, 0) : Check(0, 1);
        var model = ExpectedRefutation.Verify(broken, DiagnosticCode.PostconditionMayBeViolated);
        Assert.Equal(witness.ToString(CultureInfo.InvariantCulture), Assert.Single(model.Bindings).Value);
        using var failing = Runtime(broken);
        Assert.Equal(RuntimeVerdict.GuardFailed, failing.InvokeArguments("Compute", [witness], out _));
    }

    [Theory]
    [InlineData("void", "y == 0", "")]
    [InlineData("int", "result == y && y == 0", "\nreturn y")]
    public void PeerWriteInvalidatesHeldExitProofAndCannotRescueFailedCandidates(string output, string goal, string tail)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            CompilationResult Check(string body) => Compile(
                Refined(body + tail, goal, "int:y, int:x | (# >= y)", output), cacheDirectory: directory.FullName);
            for (var pass = 0; pass < 2; pass++)
            {
                var result = Check("set y 0\nset x 0");
                Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats
                    && d.Message.Contains($"Verification cache: {pass * 2} hits", StringComparison.Ordinal));
                Assert.Contains(result.Diagnostics, d => d.Verification is
                    { Status: ProofStatus.Proven, ElisionHeld: true, IsVacuous: false });
                Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
                Assert.Contains("__refinementCandidate", result.GeneratedCode);
            }
            Assert.NotEmpty(directory.GetFiles("*.json", SearchOption.AllDirectories));
            var broken = Check("set y -1\nset x 0");
            var model = ExpectedRefutation.Verify(broken, DiagnosticCode.PostconditionMayBeViolated);
            int Input(string name) => int.Parse(Assert.Single(model.Bindings, b => b.Name == name).Value,
                CultureInfo.InvariantCulture);
            using var failing = Runtime(broken);
            Assert.Equal(RuntimeVerdict.GuardFailed, failing.InvokeArguments("Compute", [Input("y"), Input("x")], out _));

            var blocked = Check("set y 1\nset x 0\nset y 0");
            Assert.Contains(blocked.Diagnostics, d => d.Code == DiagnosticCode.ContractVerificationUnsupported
                && d.Message.Contains("No feasible normal return", StringComparison.Ordinal));
            using var rejected = Runtime(blocked);
            Assert.Equal(RuntimeVerdict.RuntimeError, rejected.InvokeArguments("Compute", [0, 0], out var error));
            Assert.Contains("Value violates inline refinement", error);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void RefinedExitCacheDistinguishesLastWriteAndPassingMode()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var source = Refined("set x 2\nset x 1\nreturn 0", "x == 1");
            for (var pass = 0; pass < 2; pass++)
            {
                var result = Compile(source, cacheDirectory: directory.FullName);
                Assert.Contains(result.Diagnostics, d => d.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
                Assert.Contains("__refinementCandidate", result.GeneratedCode);
                Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
            }
            Assert.NotEmpty(directory.GetFiles("*.json", SearchOption.AllDirectories));
            var alias = source.Replace("(int:x", "(ref int:x", StringComparison.Ordinal)
                .Replace("\n      !\n", "\n      ! mut\n", StringComparison.Ordinal);
            Assert.Contains(Compile(alias, cacheDirectory: directory.FullName).Diagnostics,
                d => d.Code == DiagnosticCode.ContractVerificationUnsupported);
            var broken = Compile(source.Replace("set x 1", "set x 3", StringComparison.Ordinal),
                cacheDirectory: directory.FullName);
            ExpectedRefutation.Verify(broken, DiagnosticCode.PostconditionMayBeViolated);
            using var runtime = Runtime(broken);
            Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [0], out _));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void RecheckReadsNamedTargetBeforeCommitAndInvalidatesProjectedCache()
        => CheckProjectedCache("result == 1");

    [Fact]
    public void MixedExitReadsInvalidateProjectedCache()
        => CheckProjectedCache("result == x && x == 1");

    private static void CheckProjectedCache(string goal)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var (predicate, hits) in new[] { ("# >= x", 0), ("x >= #", 1), ("x >= #", 2), ("# >= x", 1) })
            {
                // Both project to x >= x at entry; on the second write x is 2, not the input.
                var source = Refined("set x 2\nset x 1\nreturn x", goal, $"int:x | ({predicate})");
                var result = Program.Compile(source, "mutable.calr", new CompilationOptions
                {
                    VerifyContracts = true, VerifyRefinements = true, Verbose = true,
                    StatusWriter = TextWriter.Null,
                    VerificationCacheOptions = new() { Enabled = true, CacheDirectory = directory.FullName }
                });
                Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
                Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats
                    && d.Message.Contains($"Verification cache: {hits} hits", StringComparison.Ordinal));
                var increasing = predicate == "# >= x";
                Assert.Contains(result.Diagnostics, d => increasing
                    ? d.Code == DiagnosticCode.ContractVerificationUnsupported
                    : d.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
                if (!increasing)
                    Assert.Contains("__refinementCandidate", result.GeneratedCode);
                using var runtime = Runtime(result);
                Assert.Equal(increasing ? RuntimeVerdict.RuntimeError : RuntimeVerdict.Completed,
                    runtime.InvokeArguments("Compute", [2], out _));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void EntryPredicateDoesNotFollowAnotherParametersWrite()
    {
        var source = Refined("set y 1\nreturn x", "result >= 1", "int:y, int:x | (# >= y)");
        var (result, model) = ExpectedRefutation.Verify(source);
        int Input(string name) => int.Parse(Assert.Single(model.Bindings, b => b.Name == name).Value,
            CultureInfo.InvariantCulture);
        var x = Input("x");
        var y = Input("y");
        Assert.True(y <= x && x < 1);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [y, x], out _));
    }

    [Fact]
    public void BooleanRechecksUseLivePeersNotEntryFacts()
    {
        var source = Refined("let bool:entry = x\nset y !y\nset x y\nreturn x != entry", "result == true",
            "bool:y, bool:x | (# == y)", "bool");
        var result = Compile(source);
        Assert.Contains(result.Diagnostics, d => d.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        foreach (var input in new[] { false, true })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [input, input], out _, out var value));
            Assert.Equal(true, value);
        }
        var (bug, witness) = ExpectedRefutation.Verify(source.Replace("return x != entry", "return x", StringComparison.Ordinal));
        Assert.Contains(witness.Bindings, b => b.Name == "y" && bool.Parse(b.Value));
        using var broken = Runtime(bug);
        Assert.Equal(RuntimeVerdict.GuardFailed, broken.InvokeArguments("Compute", [true, true], out _));
    }

    [Fact]
    public void CheckedRecheckArithmeticCannotTurnAnOverflowIntoAProof()
    {
        var partial = Compile(Refined("set x x + 1\nreturn x", "result > 0")
            .Replace("overflow unchecked", "overflow checked", StringComparison.Ordinal));
        var assumed = Assert.Single(partial.Diagnostics,
            d => d.Code == DiagnosticCode.ContractVerificationAssumed).Verification!;
        Assert.Contains(Z3Verifier.CheckedArithmeticAssumption, assumed.Assumptions);
        using var increment = Runtime(partial);
        Assert.Equal(RuntimeVerdict.Completed, increment.InvokeArguments("Compute", [0], out _));
        Assert.Equal(RuntimeVerdict.RuntimeError, increment.InvokeArguments("Compute", [int.MaxValue], out var overflow));
        Assert.Contains("OverflowException", overflow);

        var result = Compile(Refined("set x 2147483647\nreturn x", "result > 0",
            "int:x | (# + 1 != 0)").Replace("overflow unchecked", "overflow checked", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCode.ContractVerificationUnsupported);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [0], out var detail));
        Assert.Contains("OverflowException", detail);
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

    [Theory]
    [InlineData(ContractMode.Debug)]
    [InlineData(ContractMode.Release)]
    public void ArrayStoreCarriesTheReturnedLengthAndKeepsItsRuntimeGuard(ContractMode mode)
    {
        var result = Compile(ArraySource("""
            let int[]:items = new int[2]
            set items[0] x
            return items
            """, "int[]", "result.Length == 2 && result[0] == x && result[1] == 0"), mode);
        var outcome = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Verification != null).Verification!;
        Assert.Equal(ProofStatus.Proven, outcome.Status);
        Assert.True(outcome.ElisionHeld);
        Assert.DoesNotContain(Z3Verifier.NullableReferenceModelAssumption, outcome.Assumptions);
        Assert.Contains(outcome.ModelDependencies, dependency =>
            dependency.Form == ProofModelRegistry.ArrayState && dependency.ElisionHeld);
        Assert.Contains(outcome.ModelDependencies, dependency =>
            dependency.Form == ProofModelRegistry.EstablishedArrayAllocation && dependency.ElisionHeld);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
        using var runtime = Runtime(result);
        foreach (var x in new[] { int.MinValue, 0, int.MaxValue })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _, out var value));
            Assert.Equal(new[] { x, 0 }, Assert.IsType<int[]>(value));
        }
    }

    [Fact]
    public void ArrayAliasesShareStoresButScalarSnapshotsKeepTheirEarlierValue()
    {
        var result = Compile(ArraySource("""
            let int[]:items = new int[1]
            let int[]:alias = items
            let int:entry = items[0]
            set alias[0] x
            return items[0] + entry
            """, postcondition: "result == x"));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        foreach (var x in new[] { int.MinValue, -1, 0, 1, int.MaxValue })
        {
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [x], out _, out var value));
            Assert.Equal(x, Assert.IsType<int>(value));
        }
    }

    [Fact]
    public void WrongStoredValueIsRefutedAtAnExecutableCounterexample()
    {
        var (result, model) = ExpectedRefutation.Verify(ArraySource("""
            let int[]:items = new int[1]
            set items[0] x + 1
            return items[0]
            """, postcondition: "result == x"));
        var x = int.Parse(Assert.Single(model.Bindings, binding => binding.Name == "x").Value,
            CultureInfo.InvariantCulture);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [x], out var detail));
        Assert.Contains("ContractViolationException", detail);
    }

    [Fact]
    public void EqualContentsDoNotMakeDistinctFreshArraysReferenceEqual()
    {
        var result = Compile(ArraySource("""
            let int[]:first = new int[1]
            let int[]:second = new int[1]
            return first != second
            """, "bool", "result"));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [0], out _, out var value));
        Assert.True(Assert.IsType<bool>(value));
    }

    [Fact]
    public void ArrayParameterStoreRetainsTheReferenceModelAssumption()
    {
        var source = ArraySource("set items[0] x\nreturn items[0]", postcondition: "result == x")
            .Replace("(int:x)", "(int:x, int[]:items | (#.Length > 0))", StringComparison.Ordinal);
        var result = Compile(source);
        var outcome = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Verification != null).Verification!;
        Assert.Equal(ProofStatus.Assumed, outcome.Status);
        Assert.Contains(Z3Verifier.NullableReferenceModelAssumption, outcome.Assumptions);
        using var runtime = Runtime(result);
        var items = new int[1];
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [17, items], out _, out var value));
        Assert.Equal(17, Assert.IsType<int>(value));
        Assert.Equal(17, items[0]);
    }

    [Fact]
    public void DistinctParameterModelNamesItsAliasingAssumptionAndKeepsTheFailingGuard()
    {
        var source = ArraySource("set items[0] x\nset other[0] 0\nreturn items[0]", postcondition: "result == x")
            .Replace("(int:x)", "(int:x, int[]:items | (#.Length > 0), int[]:other | (#.Length > 0))",
                StringComparison.Ordinal);
        var result = Compile(source);
        var outcome = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Verification != null).Verification!;
        Assert.Equal(ProofStatus.Assumed, outcome.Status);
        Assert.Contains(Z3Verifier.ArrayParameterSeparationAssumption, outcome.Assumptions);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed,
            runtime.InvokeArguments("Compute", [17, new int[1], new int[1]], out _, out _));
        var aliased = new int[1];
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [17, aliased, aliased], out _));
    }

    [Theory]
    [InlineData("items[1]")]
    [InlineData("items[x] + 1")]
    public void UnusedArrayReadsStillRequireBoundsAtTheBindingSite(string expression)
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-unused-read-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var source = ArraySource("let int[]:items = new int[1]\nlet int:ignored = items[0]\nreturn x");
            foreach (var _ in new[] { 0, 1 })
                Assert.Contains(Compile(source, cacheDirectory: directory).Diagnostics,
                    diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
            var edited = Compile(source.Replace("items[0]", expression, StringComparison.Ordinal),
                cacheDirectory: directory);
            Assert.Contains(edited.Diagnostics, diagnostic => diagnostic.Verification?.Status == ProofStatus.Unsupported);
            Assert.DoesNotContain(edited.Diagnostics, diagnostic => diagnostic.Verification?.Status == ProofStatus.Proven);
            Assert.Contains("ContractViolationException", edited.GeneratedCode);
            using var runtime = Runtime(edited);
            Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [1], out var detail));
            Assert.Contains("IndexOutOfRangeException", detail);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("let int[]:items = new int[1]\nset items[x] x\nreturn items[0]")]
    [InlineData("let int[]:items = new int[1]\nset items[1] x\nreturn items[0]")]
    [InlineData("let int[]:items = new int[1]\nif x > 0\n  set items[0] x\nreturn items[0]")]
    [InlineData("let int[]:items = new int[x]\nreturn x")]
    public void ArrayStatesOutsideTheBoundedSurfaceRemainUnsupported(string body)
    {
        var result = Compile(ArraySource(body, postcondition: "result == x"));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Verification?.Status == ProofStatus.Unsupported);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Verification?.Status == ProofStatus.Proven);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    [Fact]
    public void UnusedParameterLengthStillRequiresTheReferenceModel()
    {
        var source = ArraySource("let int[]:items = new int[1]\nlet int:ignored = input.Length\nset items[0] x\nreturn items[0]")
            .Replace("(int:x)", "(int:x, int[]:input)", StringComparison.Ordinal);
        var result = Compile(source);
        var outcome = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Verification != null).Verification!;
        Assert.Equal(ProofStatus.Assumed, outcome.Status);
        Assert.Contains(Z3Verifier.NullableReferenceModelAssumption, outcome.Assumptions);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [1, null], out var detail));
        Assert.Contains("NullReferenceException", detail);
    }

    [Fact]
    public void CheckedReturnedInitializerDoesNotHideOverflow()
    {
        var source = ArraySource("return new int[]{x + 1}", "int[]", "result.Length == 1")
            .Replace("overflow unchecked", "overflow checked", StringComparison.Ordinal);
        var result = Compile(source);
        var outcome = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Verification != null).Verification!;
        Assert.Equal(ProofStatus.Assumed, outcome.Status);
        Assert.Contains(Z3Verifier.CheckedArithmeticAssumption, outcome.Assumptions);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [int.MaxValue], out var detail));
        Assert.Contains("OverflowException", detail);
    }

    [Fact]
    public void ArraySizeEditCannotReuseAColdOrWarmLengthProof()
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-array-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var source = ArraySource("let int[]:items = new int[2]\nreturn items.Length", postcondition: "result == 2");
            foreach (var _ in new[] { 0, 1 })
                Assert.Contains(Compile(source, cacheDirectory: directory).Diagnostics,
                    diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
            var edited = Compile(source.Replace("new int[2]", "new int[3]", StringComparison.Ordinal),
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

    [Theory]
    [InlineData("let int[]:items = new int[]{x, 0}\nreturn items[0]",
        "let int[]:items = new int[]{0, x}\nreturn items[0]")]
    [InlineData("let int[]:items = new int[2]\nset items[0] x\nreturn items[0]",
        "let int[]:items = new int[2]\nset items[1] x\nreturn items[0]")]
    public void ArrayInitializerAndStoreIndexEditsCannotReuseWarmProofs(string original, string edited)
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-array-edit-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var _ in new[] { 0, 1 })
                Assert.Contains(Compile(ArraySource(original), cacheDirectory: directory).Diagnostics,
                    diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
            var result = Compile(ArraySource(edited), cacheDirectory: directory);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Verification?.Status == ProofStatus.Refuted);
            using var runtime = Runtime(result);
            Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [17], out _));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ArrayWriteSetRecordsStoresThroughBothSourceAliases()
    {
        var options = new CompilationOptions
        {
            VerifyContracts = true,
            VerificationCacheOptions = new VerificationCacheOptions { Enabled = false }
        };
        var result = Program.Compile(ArraySource("""
            let int[]:items = new int[1]
            let int[]:alias = items
            set items[0] x
            set alias[0] x
            return items[0]
            """), "write-set.calr", options);
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics.Errors.Select(error => error.Message)));
        Assert.Equal(new[] { "alias", "items" }, Assert.Single(options.VerificationResults!.Functions).ArrayWriteSet);
    }

    [Fact]
    public void ArrayElementEntryPredicatesWaitForMutationRecheckModeling()
    {
        var source = ArraySource("set items[0] -1\nreturn 0", postcondition: "result == 0")
            .Replace("(int:x)", "(int:x, int[]:items | (#[0] >= 0))", StringComparison.Ordinal);
        var result = Compile(source);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Verification is { Status: ProofStatus.Unsupported } proof
            && proof.Reason!.Contains("refinement rechecks", StringComparison.Ordinal));
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    [Theory]
    [InlineData("var int[]:items = new int[1]\nset items[0] x\nreturn items[0]", false)]
    [InlineData("let int[]:items = new int[1]\nvar int[]:alias = items\nset alias[0] x\nreturn items[0]", false)]
    [InlineData("let int[]:items = new int[1]\nset items[0] x\nreturn items[0]", true)]
    public void MutableSourcesAndObliviousModulesKeepArrayDemotion(string body, bool oblivious)
    {
        var source = ArraySource(body);
        if (oblivious)
            source = source.Replace("overflow unchecked", "overflow unchecked nullable oblivious", StringComparison.Ordinal);
        var result = Compile(source);
        var outcome = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Verification != null).Verification!;
        Assert.Equal(ProofStatus.Assumed, outcome.Status);
        Assert.Contains(Z3Verifier.NullableReferenceModelAssumption, outcome.Assumptions);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [17], out _, out var value));
        Assert.Equal(17, Assert.IsType<int>(value));
    }

    [Fact]
    public void ObliviousModuleCannotReuseAnEstablishedArrayProofFromTheWarmCache()
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-array-nullability-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var source = ArraySource("let int[]:items = new int[1]\nset items[0] x\nreturn items[0]");
            foreach (var _ in new[] { 0, 1 })
                Assert.Contains(Compile(source, cacheDirectory: directory).Diagnostics,
                    diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
            var oblivious = source.Replace("overflow unchecked", "overflow unchecked nullable oblivious", StringComparison.Ordinal);
            foreach (var _ in new[] { 0, 1 })
            {
                var result = Compile(oblivious, cacheDirectory: directory);
                var outcome = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Verification != null).Verification!;
                Assert.Equal(ProofStatus.Assumed, outcome.Status);
                Assert.Contains(Z3Verifier.NullableReferenceModelAssumption, outcome.Assumptions);
                Assert.Contains("ContractViolationException", result.GeneratedCode);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void FreshArrayStoresDoNotReadUnrelatedArrayOrStringParameters()
    {
        var source = ArraySource("let int[]:items = new int[1]\nset items[0] x\nreturn items[0]")
            .Replace("(int:x)", "(int:x, int[]:unusedFirst, int[]:unusedSecond, string:unusedText)",
                StringComparison.Ordinal);
        var result = Compile(source);
        var outcome = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Verification != null).Verification!;
        Assert.Equal(ProofStatus.Proven, outcome.Status);
        Assert.Empty(outcome.Assumptions);
        Assert.True(outcome.ElisionHeld);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed,
            runtime.InvokeArguments("Compute", [17, null, null, null], out _, out var value));
        Assert.Equal(17, Assert.IsType<int>(value));
    }

    [Fact]
    public void ContradictoryArrayEntryPredicatesCannotBecomeCleanAllocationProofs()
    {
        var source = ArraySource("let int[]:items = new int[1]\nset items[0] x\nreturn items[0]")
            .Replace("(int:x)", "(int:x | (# > 0 && # < 0))", StringComparison.Ordinal);
        var result = Compile(source);
        var outcomes = result.Diagnostics.Where(diagnostic => diagnostic.Verification != null)
            .Select(diagnostic => diagnostic.Verification!).ToArray();
        Assert.Contains(outcomes, outcome => outcome.IsVacuous);
        Assert.DoesNotContain(outcomes, outcome => outcome.Status == ProofStatus.Proven && !outcome.IsVacuous);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    private const string CounterLoop = """
        var int:n = 0
        while n < 3
          invariant n >= 0 && n <= 3
          set n n + 1
          continue
        return n
        """;

    [Fact]
    public void WrittenExitPathsInvalidateWarmProofsAndReplayAtTheFirstHead()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var source = Source(CounterLoop, postcondition: "result == 3");
            foreach (var transfer in new[] { "break", "return 7", "return n" })
            {
                var guarded = source.Replace("set n", $"if n == 0\n          {transfer}\n        set n", StringComparison.Ordinal);
                foreach (var cache in new[] { null, directory })
                {
                    var valid = Compile(source, cacheDirectory: cache);
                    Assert.Contains(valid.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven);
                    var result = Compile(guarded, cacheDirectory: cache);
                    Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.LoopExitRefuted);
                    ExpectedRefutation.Verify(result, DiagnosticCode.LoopExitRefuted);
                    using var runtime = Runtime(result);
                    Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [0], out _, out _));
                }
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("n < 3", "n < 4")]
    [InlineData("n <= 3", "n <= 2")]
    [InlineData("n = 0", "n = 4")]
    [InlineData("continue", "break")]
    [InlineData("continue", "return 7")]
    [InlineData("n + 1", "n * 2")]
    public void WrittenCounterEditsCannotReuseExitProof(string before, string after)
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var source = Source(CounterLoop, postcondition: "result == 3");
            var valid = Compile(source, cacheDirectory: directory);
            Assert.Contains(valid.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven);
            var changed = source.Replace(before, after, StringComparison.Ordinal);
            foreach (var cache in new[] { directory, null })
            {
                var result = Compile(changed, cacheDirectory: cache);
                Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven);
                Assert.Contains(result.Diagnostics, d => d.Verification?.Status == ProofStatus.Unsupported);
                Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void WrittenCounterConditionalContinueSkipsTheUpdate()
    {
        var source = Source(CounterLoop.Replace("set n", "if n == 3\n    continue\n  set n", StringComparison.Ordinal)
            .Replace("n < 3", "n < 4", StringComparison.Ordinal), postcondition: "result == 3");
        var result = Compile(source);
        Assert.Equal(2, result.Diagnostics.Count(d => d.Code == DiagnosticCode.LoopPhaseProven));
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven);
    }

    [Fact]
    public void WrittenCounterChecksEachPhaseAndRechecksChangedUpdates()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var source = Source(CounterLoop, postcondition: "result == 3");
            var valid = Compile(source, cacheDirectory: directory);
            Assert.Equal(3, valid.Diagnostics.Count(d => d.Verification is
                { Status: ProofStatus.Proven, IsVacuous: false, ElisionHeld: true }));
            Assert.Contains("ContractKind.Invariant", valid.GeneratedCode);
            Assert.Contains("ContractKind.Ensures", valid.GeneratedCode);
            using var runtime = Runtime(valid);
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [0], out _, out var value));
            Assert.Equal(3, value);

            var broken = Compile(source.Replace("n + 1", "n + 2", StringComparison.Ordinal), cacheDirectory: directory);
            Assert.Single(broken.Diagnostics, d => d.Code == DiagnosticCode.LoopPreservationRefuted);
            var model = ExpectedRefutation.Verify(broken, DiagnosticCode.LoopPreservationRefuted);
            var bindings = model.Bindings.ToDictionary(b => b.Name, b => b.Value);
            Assert.Equal("2", bindings["pre.n"]);
            Assert.Equal("4", bindings["post.n"]);
            Assert.DoesNotContain(broken.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven);
            using var failing = Runtime(broken);
            Assert.Equal(RuntimeVerdict.GuardFailed, failing.InvokeArguments("Compute", [0], out _, out _));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("4", "result == 3", DiagnosticCode.LoopEntryRefuted)]
    [InlineData("3", "result == 2", DiagnosticCode.LoopExitRefuted)]
    public void WrittenCounterRefutationsExecute(string initial, string post, string code)
    {
        var result = Compile(Source(CounterLoop.Replace("n = 0", "n = " + initial, StringComparison.Ordinal),
            postcondition: post));
        ExpectedRefutation.Verify(result, code);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [0], out _, out _));
    }

    [Fact]
    public void WeakInvariantIsNotAReachablePostconditionCounterexample()
    {
        var result = Compile(Source(CounterLoop.Replace(" && n <= 3", "", StringComparison.Ordinal),
            postcondition: "result == 3"));
        Assert.Contains(result.Diagnostics, d => d.Verification?.Reason?.Contains("insufficient at loop exit") == true);
        Assert.DoesNotContain(result.Diagnostics, d => d.Verification?.Status == ProofStatus.Refuted);
    }

    [Theory]
    [InlineData("n < 3", "n < 0", "satisfiable")]
    [InlineData("n + 1", "n + 2147483647", "overflow")]
    public void WrittenCounterRequiresFeasibleAndSafeBackEdge(string before, string after, string reason)
    {
        var source = Source(CounterLoop.Replace(before, after, StringComparison.Ordinal), postcondition: "result == 3")
            .Replace("overflow unchecked", "overflow checked", StringComparison.Ordinal);
        var result = Compile(source);
        Assert.Contains(result.Diagnostics, d => d.Verification is { Status: ProofStatus.Unsupported } outcome
            && outcome.Reason?.Contains(reason, StringComparison.Ordinal) == true);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven);
        Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
    }

    [Fact]
    public void PreservationHavocsEvenWhenTheOnlyReachableStepPreservesTheInvariant()
    {
        var source = Source(CounterLoop.Replace("n = 0", "n = 1", StringComparison.Ordinal)
            .Replace("n + 1", "n + 2", StringComparison.Ordinal), postcondition: "result == 3");
        var result = Compile(source);
        Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.LoopPreservationRefuted);
        var model = ExpectedRefutation.Verify(result, DiagnosticCode.LoopPreservationRefuted);
        Assert.Contains(model.Bindings, b => b.Name == "pre.n" && b.Value == "2");
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.LoopExitRefuted);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [0], out _, out var actual));
        Assert.Equal(3, actual);
    }

    private static string ArraySource(string body, string output = "int", string postcondition = "result == x")
        => Source(body, output, postcondition)
            .Replace("\n      !\n", "\n      ! alloc, mut\n", StringComparison.Ordinal);

    private static GeneratedRuntime Runtime(CompilationResult result) => GeneratedRuntime.Compile(
        "MutableLocal_" + Guid.NewGuid().ToString("N"), result.GeneratedCode, "MutableLocal");

    private static CompilationResult Compile(
        string source, ContractMode mode = ContractMode.Debug, string? cacheDirectory = null)
    {
        var result = Program.Compile(source, "mutable.calr", new CompilationOptions
        {
            VerifyContracts = true,
            VerifyRefinements = true,
            Verbose = cacheDirectory != null,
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
