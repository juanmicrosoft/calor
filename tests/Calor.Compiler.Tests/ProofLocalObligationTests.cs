using System.Reflection;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification.Obligations;
using Calor.Compiler.Verification.Z3;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1516: a §PROOF may read an immutable §B local whose value at the proof is its definition.
/// Soundness first: a local whose value at the proof is not known (escaping, shadowed, bound on
/// only some paths, defined from changing state) must never let the proof be Discharged, which
/// deletes the runtime guard.
/// </summary>
public sealed class ProofLocalObligationTests
{
    [Theory]
    [InlineData("unchecked", "x + (1 + 1)")]
    [InlineData("unchecked", "((3 * 2) - 4) + x")]
    [InlineData("checked", "x + (1 + 1)")]
    [InlineData("checked", "(1 << 1) + x")]
    public void CompoundConstantGuardMatchesClr(string mode, string sum)
    {
        var source = $$"""
            module Probe Probe overflow {{mode}}
              func Explicit public (uint:x) → void
                !
                proof {{sum}} > x
              func Signed public (uint:x, int:n) → bool
                !
                let int:k = 1 + 1
                return (k + x > x) && (x + ((n - n) + 2) > x)
            """;
        var options = new CompilationOptions
        {
            VerifyRefinements = true, VerifyContracts = true, ElideProvenGuards = true,
            VerificationCacheOptions = new() { Enabled = false }, StatusWriter = TextWriter.Null
        };
        var result = Program.Compile(source, "probe.calr", options);
        Assert.NotNull(options.ObligationResults);
        var proof = Assert.Single(options.ObligationResults.Obligations, o => o.Kind == ObligationKind.ProofObligation);
        AssertNotDischarged(proof);
        if (mode == "unchecked")
            Assert.Equal(ObligationStatus.Failed, proof.Status);
        Assert.Contains("Proof obligation", result.GeneratedCode);
        var compilation = CSharpCompilation.Create("Probe_" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(GeneratedCSharpCompiler.GlobalUsingsPreamble + result.GeneratedCode)],
            GeneratedCSharpCompiler.References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emission = compilation.Emit(stream);
        Assert.True(emission.Success, string.Join("\n", emission.Diagnostics));
        var module = Assembly.Load(stream.ToArray()).GetType("Probe.ProbeModule")!;
        var method = module.GetMethod("Explicit")!;
        var signed = module.GetMethod("Signed")!.CreateDelegate<Func<uint, int, bool>>();
        foreach (var x in new[] { 0u, uint.MaxValue - 2, uint.MaxValue - 1, uint.MaxValue })
        {
            Assert.True(signed(x, int.MinValue));
            Assert.True(signed(x, int.MaxValue));
            if (x <= uint.MaxValue - 2)
                method.Invoke(null, [x]);
            else
                Assert.IsType(mode == "checked" ? typeof(OverflowException) : typeof(InvalidOperationException),
                    Assert.Throws<TargetInvocationException>(() => method.Invoke(null, [x])).InnerException);
        }
    }

    [Fact]
    public void NewlyProvenUIntBoundKeepsBothGuardsOnColdAndWarmCompiles()
    {
        Assert.True(Z3ContextFactory.IsAvailable);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var elide in new[] { true, true, false })
            {
                var options = new CompilationOptions
                {
                    VerifyContracts = true, VerifyRefinements = true, ElideProvenGuards = elide,
                    VerificationCacheOptions = new() { Enabled = true, CacheDirectory = directory.FullName },
                    StatusWriter = TextWriter.Null
                };
                var result = Program.Compile("""
                    module Twin Twin overflow unchecked
                      func Probe public (uint:x) → void
                        !
                        proof x + (1 + 1) <= 4294967295u
                      func Bound public (uint:x) → bool
                        !
                        => result
                        return (1 + 1) + x <= 4294967295u
                    """, "twin.calr", options);
                Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
                var proof = Assert.Single(options.ObligationResults!.Obligations,
                    o => o.Kind == ObligationKind.ProofObligation);
                Assert.Equal(ObligationStatus.Discharged, proof.Status);
                var post = Assert.Single(options.VerificationResults!.Functions
                    .SelectMany(f => f.PostconditionResults)).EffectiveOutcome;
                foreach (var outcome in new[] { proof.Outcome!, post })
                {
                    Assert.False(outcome.IsVacuous);
                    Assert.Equal("proven (elision held)", outcome.DisplayStatus);
                    Assert.Contains(outcome.ModelDependencies, m => m.Form == "uint-constant-promotion" && m.ElisionHeld);
                }
                Assert.Contains("Proof obligation [", result.GeneratedCode);
                Assert.Contains("ContractKind.Ensures", result.GeneratedCode);
                Assert.Contains(directory.GetFiles("*.json", SearchOption.AllDirectories),
                    f => File.ReadAllText(f.FullName).Contains("uint-constant-promotion"));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void RuntimeSignedOperandDoesNotAcquireConstantConversion()
    {
        Assert.True(Z3ContextFactory.IsAvailable);
        Assert.Equal(ObligationStatus.Discharged, SolveProof("""
            let int:k = 1 + 1
            proof (k + x > x) && (x + ((n - n) + 2) > x)
            """, "uint:x, int:n").Status);
    }

    [Fact]
    public void SubstitutedCompoundLocalStillUsesLongAtUIntMaxValue()
    {
        Assert.True(Z3ContextFactory.IsAvailable);
        var options = new CompilationOptions
        {
            VerifyContracts = true, VerificationCacheOptions = new() { Enabled = false },
            StatusWriter = TextWriter.Null
        };
        var result = Program.Compile("""
            module Probe Probe overflow unchecked
              func Larger public (uint:x) → bool
                !
                => result
                let int:k = 1 + 1
                return x + k > x
            """, "local.calr", options);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
        var outcome = Assert.Single(Assert.Single(options.VerificationResults!.Functions)
            .PostconditionResults).EffectiveOutcome;
        Assert.Equal(Verification.ProofStatus.Proven, outcome.Status);
        Assert.False(outcome.IsVacuous);
    }

    private static Obligation SolveProof(string body, string parameters = "int:x", string prelude = "")
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        var source = $$"""
            module Test Test block
              {{prelude}}
              func Check private ({{parameters}}) → void
            {{Indent(body)}}
            """;
        return SolveModule(source);
    }

    private static Obligation SolveModule(string source)
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Select(d => d.ToString())));
        var proofId = Assert.Single(RecursiveAstWalker.DescendantsAndSelf(module).OfType<ProofObligationNode>()).Id;

        var tracker = new ObligationTracker();
        new ObligationGenerator(tracker).Generate(module);
        using (var solver = new ObligationSolver(Z3ContextFactory.Create()))
            solver.SolveAll(tracker, module);
        return Assert.Single(tracker.Obligations,
            o => o.Kind == ObligationKind.ProofObligation && o.SourceProofId == proofId);
    }

    private static string Indent(string body)
        => string.Join("\n", body.Trim('\n').Split('\n').Select(line => "    " + line));

    private static void AssertNotDischarged(Obligation obligation, string? reason = null)
    {
        Assert.NotEqual(ObligationStatus.Discharged, obligation.Status);
        if (reason != null)
        {
            Assert.Equal(ObligationStatus.Unsupported, obligation.Status);
            Assert.Contains(reason, obligation.Outcome?.Reason ?? obligation.CounterexampleDescription ?? "");
        }
    }

    // ───── Positive: an immutable local now proves ─────

    [SkippableFact]
    public void WebsiteTransferExample_Discharges()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        var source = """
            module Banking Banking block
              func Transfer (int:balance, int:amount | ((# > 0) && (balance >= #))) → int
                !
                let int:newBalance = (balance - amount)
                proof{"non-negative"} (newBalance >= 0)
                return newBalance
            """;
        var options = new CompilationOptions { VerifyRefinements = true };
        Program.Compile(source, "test.calr", options);

        var proof = Assert.Single(options.ObligationResults!.Obligations,
            o => o.Kind == ObligationKind.ProofObligation);
        Assert.Equal(ObligationStatus.Discharged, proof.Status);
    }

    [SkippableFact]
    public void LiteralLocal_Discharges()
        => Assert.Equal(ObligationStatus.Discharged, SolveProof("""
            let int:k = 5
            proof (k == 5)
            """).Status);

    [SkippableFact]
    public void ChainedLocals_Discharge()
        => Assert.Equal(ObligationStatus.Discharged, SolveProof("""
            let int:a = (x + 1)
            let int:b = (a * 2)
            proof (b > x)
            """, "int:x | ((# >= 0) && (# < 1000))").Status);

    [SkippableFact]
    public void UntypedBoolLocal_Discharges()
        => Assert.Equal(ObligationStatus.Discharged, SolveProof("""
            let positive = (x > 0)
            proof positive
            """, "int:x | (# > 0)").Status);

    [SkippableFact]
    public void LocalBoundBeforeBranch_ProvesInsideIt()
        => Assert.Equal(ObligationStatus.Discharged, SolveProof("""
            let int:k = (0 - 3)
            if (x > k)
              proof (x > (k - 1))
            """).Status);

    [SkippableFact]
    public void LocalBoundInsideGuardedBody_ProvesInSameBody()
        => Assert.Equal(ObligationStatus.Discharged, SolveProof("""
            if (x > 0)
              let int:y = x
              proof (y > 0)
            """).Status);

    [SkippableFact]
    public void MutableScalar_IsProvenWithGuardHeld()
    {
        var proof = SolveProof("""
            var int:m = 5
            proof (m == 5)
            """);
        Assert.Equal(ObligationStatus.Discharged, proof.Status);
        Assert.True(proof.Outcome!.ElisionHeld);
    }

    // ───── Soundness negatives: never Discharged ─────

    [SkippableFact]
    public void ReassignedMutableLocal_IsNotDischarged()
        => Assert.Equal(ObligationStatus.Failed, SolveProof("""
            var int:m = 5
            set m -1
            proof (m >= 0)
            """).Status);

    [SkippableTheory]
    [InlineData("var int:m = x\nMutate(in m)\nproof m == x")]
    [InlineData("var int:m = x\nset x 0\nproof m == x")]
    [InlineData("var int:m = x\nif x > 0\n  var int:m = 0\nproof m == x")]
    [InlineData("if x > 0\n  var int:m = x\nproof m == x")]
    [InlineData("var int:m = missing\nproof m == m")]
    [InlineData("var int:m = x\nif x > 0\n  proof m == x")]
    public void AmbiguousOrUnmodeledScalarStateKeepsTheGuard(string body)
        => Assert.Equal(ObligationStatus.Unsupported, SolveProof(body).Status);

    [SkippableFact]
    public void MutableStringStillRefusesEstablishedReferenceProof()
        => Assert.Equal(ObligationStatus.Unsupported, SolveProof("""
            var string:t = s
            proof !string.IsNullOrEmpty(t) || t == ""
            """, "string:s").Status);

    [SkippableFact]
    public void LocalDefinedFromReassignedParameter_IsRefused()
        => AssertNotDischarged(SolveProof("""
            let int:y = x
            set x (x + 1)
            proof (y == x)
            """), "is defined from 'x'");

    [SkippableFact]
    public void LocalReboundByRefArgument_IsRefused()
        => AssertNotDischarged(SolveProof("""
            let int:y = 1
            Mutate(ref y)
            proof (y == 1)
            """), "local 'y' is reassigned");

    [SkippableFact]
    public void LocalBoundInBranchNotEnclosingProof_IsRefused()
        => AssertNotDischarged(SolveProof("""
            if (x > 0)
              let int:y = 1
            else
              proof (y == 1)
            """), "is not bound on every path to the proof");

    [SkippableFact]
    public void LocalBoundAfterProof_IsRefused()
        => AssertNotDischarged(SolveProof("""
            proof (y == 1)
            let int:y = 1
            """), "is not bound on every path to the proof");

    [SkippableFact]
    public void LocalBoundInEarlierLoopIteration_IsRefused()
        => AssertNotDischarged(SolveProof("""
            while (x > 0)
              proof (y == 1)
              let int:y = 1
            """), "is not bound on every path to the proof");

    [SkippableFact]
    public void LocalShadowingParameter_IsRefused()
        => AssertNotDischarged(SolveProof("""
            let int:x = -1
            proof (x > 0)
            """, "int:x | (# > 0)"), "shares its name with a parameter");

    // Review round 3: an `in` argument exposes the local's storage to the callee.
    [SkippableFact]
    public void LocalPassedAsInArgument_IsRefused()
        => AssertNotDischarged(SolveProof("""
            let int:k = 1
            Mutate(in k)
            proof (k == 1)
            """), "local 'k' is reassigned, passed by reference");

    [SkippableFact]
    public void LocalInModuleWithOperatorOverloads_IsRefused()
        => AssertNotDischarged(SolveModule("""
            module Test Test block
              class Probe
                op == (Probe:a, Probe:b) → bool
                  !
                  return true
                op != (Probe:a, Probe:b) → bool
                  !
                  return false
              func Check private (int:x) → void
                let int:k = 1
                proof (k == 1)
            """), "operator overloads");

    [SkippableFact]
    public void LocalBoundTwice_IsRefused()
        => AssertNotDischarged(SolveProof("""
            if (x > 0)
              let int:y = 1
              proof (y == 1)
            else
              let int:y = -1
            """), "is bound more than once");

    [SkippableFact]
    public void LocalDefinedFromLoopVariable_IsRefused()
        => AssertNotDischarged(SolveProof("""
            for i from 0 to 10 step 1
              let int:d = i
              proof (d >= 0)
            """), "is defined from 'i'");

    [SkippableFact]
    public void FalseClaimAboutLocal_Fails()
    {
        var proof = SolveProof("""
            let bool:positive = (x > 0)
            proof positive
            """);
        Assert.Equal(ObligationStatus.Failed, proof.Status);
    }

    [SkippableFact]
    public void FalseClaimAboutArithmeticLocal_IsNotDischarged()
        => AssertNotDischarged(SolveProof("""
            let int:k = (x + 1)
            proof (k < x)
            """, "int:x | ((# >= 0) && (# < 100))"));

    [SkippableFact]
    public void LocalDefinitionThatMayOverflow_IsNotDischarged()
    {
        // Without bounds on x, (+ x 1) overflows at int.MaxValue; the proof needs the checked add
        // to complete, so the guard stays.
        var proof = SolveProof("""
            let int:k = (x + 1)
            proof (k > x)
            """);
        Assert.NotEqual(ObligationStatus.Discharged, proof.Status);
    }

    [SkippableFact]
    public void WideningLocal_IsRefused()
        => AssertNotDischarged(SolveProof("""
            let long:w = x
            proof (w == x)
            """), "the conversion is not modeled");

    [SkippableFact]
    public void LocalDefinedByCall_IsRefused()
        => AssertNotDischarged(SolveProof("""
            let int:y = Next(x)
            proof (y > x)
            """), "has a defining expression the verifier does not model");

    [SkippableFact]
    public void LocalDefinedFromField_IsRefused()
        => AssertNotDischarged(SolveProof("""
            let int:y = count
            proof (y == count)
            """), "is defined from 'count'");

    [SkippableFact]
    public void LocalInBodyWithRawCSharp_IsRefused()
        => AssertNotDischarged(SolveProof("""
            let int:y = 1
            raw statement 24
            int sink = (y = -5);
            proof (y == 1)
            """), "raw C#");

    // ───── Genuinely untranslatable proofs still report Unsupported ─────

    [SkippableFact]
    public void ProofWithCall_StillUnsupported()
    {
        var proof = SolveProof("""
            proof (Next(x) > x)
            """);
        Assert.Equal(ObligationStatus.Unsupported, proof.Status);
    }

    [SkippableFact]
    public void ProofOverUnboundName_StillReportsUnknownVariable()
        => AssertNotDischarged(SolveProof("""
            proof (missing > 0)
            """), "Unknown variable 'missing'");
}
