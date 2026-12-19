using System.Globalization;
using Calor.Compiler;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Obligations;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using Calor.Verification.Tests.VerifierRuntimeDifferential;
using Microsoft.Z3;
using Xunit;

namespace Calor.Verification.Tests;

public sealed class QueryScopedDeclarationTests
{
    private static string Guarded(string body) => Source("int:x | (# >= -10)", "int", null, body + "\nreturn x")
        .Replace("\n      !\n", "\n      ! alloc, throw\n", StringComparison.Ordinal);

    [Fact]
    public void ThrowFallthroughHoldsBothBoundsAndRetainsRuntimeGuardsAcrossEdits()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var source = Guarded("""
                if x <= 0
                  throw new ArgumentException("low")
                if x > 10
                  throw new ArgumentException("high")
                proof x > 0 && x <= 10
                """);
            var (result, options) = Compile(source, directory);
            Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats
                && d.Message.Contains("1 misses", StringComparison.Ordinal));
            var check = Assert.Single(options.ObligationResults!.Obligations, o => o.Kind == ObligationKind.ProofObligation);
            Assert.Equal(ProofStatus.Proven, check.Outcome!.Status);
            Assert.True(check.Outcome.ElisionHeld);
            Assert.Contains(check.Outcome.ModelDependencies, d => d.Form == ProofModelRegistry.ThrowFallthrough);
            Assert.Contains("throw new InvalidOperationException", result.GeneratedCode);
            // Only contracts are cached. The body obligation must be solved again
            // even when the companion contract is served from a warm cache.
            var (warm, repeated) = Compile(source, directory);
            Assert.Contains(warm.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats
                && d.Message.Contains("1 hits", StringComparison.Ordinal));
            Assert.Equal(result.GeneratedCode, warm.GeneratedCode);
            Assert.True(Assert.Single(repeated.ObligationResults!.Obligations,
                o => o.Kind == ObligationKind.ProofObligation).Outcome is { Status: ProofStatus.Proven, ElisionHeld: true });
            using var runtime = Runtime(result);
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [10], out _, out var value));
            Assert.Equal(10, value);
            Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [0], out var error, out _));
            Assert.Contains("ArgumentException", error);
            Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [11], out error, out _));
            Assert.Contains("ArgumentException", error);

            var (edited, changed) = Compile(source.Replace("x <= 0", "x < 0", StringComparison.Ordinal), directory);
            var stale = Assert.Single(changed.ObligationResults!.Obligations, o => o.Kind == ObligationKind.ProofObligation);
            Assert.Equal(ProofStatus.Unsupported, stale.Outcome!.Status);
            Assert.Contains(edited.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats
                && d.Message.Contains("1 hits", StringComparison.Ordinal));
            using var failing = Runtime(edited);
            Assert.Equal(RuntimeVerdict.GuardFailed, failing.InvokeArguments("Compute", [0], out _, out _));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("string")]
    [InlineData("int[]")]
    [InlineData("object")]
    [InlineData("double")]
    public void UnreadNonprimitiveDoesNotDemoteEitherChannel(string type)
    {
        var (contract, _) = Compile(Source(
            $"int:x, {type}:unused", "int", "result == x", "return x"));
        var post = Assert.Single(contract.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCode.PostconditionProven).Verification!;
        Assert.Equal(ProofStatus.Proven, post.Status);
        Assert.True(post.ElisionHeld);
        Assert.Equal(ProofModelRegistry.QueryLocalDeclarations, Assert.Single(post.ModelDependencies).Form);
        Assert.Contains("ContractViolationException", contract.GeneratedCode);

        var (proof, options) = Compile(Source(
            $"int:x, {type}:unused", "void", null, "proof x == x"));
        var obligation = Assert.Single(options.ObligationResults!.Obligations,
            item => item.Kind == ObligationKind.ProofObligation);
        Assert.Equal(ProofStatus.Proven, obligation.Outcome!.Status);
        Assert.True(obligation.Outcome.ElisionHeld);
        Assert.Contains("throw new InvalidOperationException", proof.GeneratedCode);
    }

    [Theory]
    [InlineData("return s.Contains(\"a\")")]
    [InlineData("let string:alias = s\nreturn alias.Contains(\"a\")")]
    public void BodyOnlyAndTransitiveStringReadsRemainAssumed(string body)
    {
        var (result, _) = Compile(Source("string:s", "bool", "result || !result", body));
        var outcome = Assert.Single(result.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCode.ContractVerificationAssumed).Verification!;
        Assert.Equal(ProofStatus.Assumed, outcome.Status);
        Assert.Contains(Z3Verifier.StringModelAssumption, outcome.Assumptions);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    [Fact]
    public void StringReadOnlyByAnotherParametersRefinementStillEntersTheQuery()
    {
        var (result, _) = Compile(Source(
            "string:s, int:x | (# >= s.Length)", "int", "result >= 0", "return x"));
        var outcome = Assert.Single(result.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCode.ContractVerificationAssumed).Verification!;
        Assert.Contains(Z3Verifier.StringModelAssumption, outcome.Assumptions);
    }

    [Fact]
    public void UnusedUnsupportedResultDoesNotBlockAnIntegerClause()
    {
        var (result, _) = Compile(Source("int:x, double:d", "double", "x == x", "return d"));
        var outcome = Assert.Single(result.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCode.PostconditionProven).Verification!;
        Assert.True(outcome.ElisionHeld);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    [Fact]
    public void UnsupportedReadInAnAssertedFactRefusesEvenAnIndependentProof()
    {
        var (_, options) = Compile(Source("int:x, double:d", "void", null, """
            if d > 0
              proof x == x
            """));
        var proof = Assert.Single(options.ObligationResults!.Obligations,
            item => item.Kind == ObligationKind.ProofObligation);
        Assert.Equal(ProofStatus.Unsupported, proof.Outcome!.Status);
        Assert.Equal(ContractTranslator.DiagnoseUnsupportedType("double"), proof.Outcome.Reason);
    }

    [Fact]
    public void UnsupportedTypeReadOnlyByBodyConditionStillRefuses()
    {
        var (result, _) = Compile(Source("double:extra", "int", "result >= 0", """
            if extra == extra
              return 1
            return 0
            """));
        var outcome = Assert.Single(result.Diagnostics,
            diagnostic => diagnostic.Verification?.Status == ProofStatus.Unsupported).Verification!;
        Assert.Equal(ContractTranslator.DiagnoseUnsupportedType("double"), outcome.Reason);
        Assert.DoesNotContain(result.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCode.PostconditionProven);
    }

    [Fact]
    public void BodyOnlyLongArrayReadCannotUseTheLegacyInt32ElementDefault()
    {
        var source = Source("long[]:values", "long", "result <= 2147483647", """
            if values.Length > 0
              return values[0]
            return 0L
            """);
        var (result, _) = ExpectedRefutation.Verify(source);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed,
            runtime.InvokeArguments("Compute", [new[] { long.MaxValue }], out var detail));
        Assert.Contains("ContractViolationException", detail);
    }

    [Fact]
    public void RecordedNullStringBugMovedIntoTheBodyIsNeverProven()
    {
        var (result, _) = Compile(Source("string:s", "bool", "result",
            "return !string.IsNullOrEmpty(s) || s == \"\""));
        var outcome = Assert.Single(result.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCode.ContractVerificationAssumed).Verification!;
        Assert.Equal(ProofStatus.Assumed, outcome.Status);
        Assert.Contains(Z3Verifier.StringModelAssumption, outcome.Assumptions);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", [null], out var detail));
        Assert.Contains("ContractViolationException", detail);
    }

    [Fact]
    public void UnreadDoubleDoesNotHideAnExecutableBehavioralRefutation()
    {
        var (result, model) = ExpectedRefutation.Verify(
            Source("int:x, double:unused", "int", "result == x + 1", "return x"));
        var x = int.Parse(Assert.Single(model.Bindings, binding => binding.Name == "x").Value,
            CultureInfo.InvariantCulture);
        using var runtime = Runtime(result);
        Assert.Equal(RuntimeVerdict.GuardFailed,
            runtime.InvokeArguments("Compute", [x, 0.0], out var detail));
        Assert.Contains("ContractViolationException", detail);
    }

    [Fact]
    public void ImmutableProofLocalReadsItsTypedParameterTransitively()
    {
        var (result, options) = Compile(Source("int:x, double:unused", "void", null, """
            let int:copy = x
            proof copy == x
            """));
        var obligation = Assert.Single(options.ObligationResults!.Obligations,
            item => item.Kind == ObligationKind.ProofObligation);
        Assert.Equal(ProofStatus.Proven, obligation.Outcome!.Status);
        Assert.True(obligation.Outcome.ElisionHeld);
        Assert.Contains("throw new InvalidOperationException", result.GeneratedCode);
    }

    [Fact]
    public void FreeArrayFirstReadInsideQuantifierKeepsItsTrueTypeAfterScopeExit()
    {
        using var context = Z3ContextFactory.Create();
        var translator = new ContractTranslator(context);
        Assert.True(translator.RegisterVariable("values", "long[]"));
        var element = new ArrayAccessNode(TextSpan.Empty,
            new ReferenceNode(TextSpan.Empty, "values"), new ReferenceNode(TextSpan.Empty, "i"));
        var quantified = new ForallExpressionNode(TextSpan.Empty,
            [new QuantifierVariableNode(TextSpan.Empty, "i", "int")],
            new BinaryOperationNode(TextSpan.Empty, BinaryOperator.Equal, element, element));
        Assert.NotNull(translator.TranslateBoolExpr(quantified));
        Assert.Equal("long[]", translator.Variables["values"].Type);
        Assert.Contains("values$length", translator.Variables.Keys);
        Assert.DoesNotContain("i", translator.Variables.Keys);
        var direct = new ArrayAccessNode(TextSpan.Empty,
            new ReferenceNode(TextSpan.Empty, "values"), new IntLiteralNode(TextSpan.Empty, 0));
        Assert.Equal(64u, Assert.IsAssignableFrom<BitVecExpr>(translator.Translate(direct)).SortSize);
        Assert.True(translator.TouchedNullableReferenceSort);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownArrayCannotInventAnElementSortOrFreeLength(bool lengthOnly)
    {
        using var context = Z3ContextFactory.Create();
        var translator = new ContractTranslator(context);
        var unknown = new ReferenceNode(TextSpan.Empty, "unknown");
        ExpressionNode expression = lengthOnly
            ? new ArrayLengthNode(TextSpan.Empty, unknown)
            : new ArrayAccessNode(TextSpan.Empty, unknown, new IntLiteralNode(TextSpan.Empty, 0));
        Assert.Null(translator.Translate(expression));
        Assert.Empty(translator.Variables);
        Assert.Contains("Unknown array variable", translator.LastRefusalReason);
    }

    [Fact]
    public void WarmQueryCannotReuseAProofAfterItsBodyStartsReadingTheString()
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-query-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var source = Source("string:s", "int", "result >= 0", "return 0");
            foreach (var _ in new[] { 0, 1 })
            {
                var (result, _) = Compile(source, directory);
                Assert.Contains(result.Diagnostics,
                    diagnostic => diagnostic.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
                Assert.Contains("ContractViolationException", result.GeneratedCode);
            }
            var (edited, _) = Compile(source.Replace("return 0", "return s.Length", StringComparison.Ordinal), directory);
            Assert.Contains(edited.Diagnostics,
                diagnostic => diagnostic.Verification is { Status: ProofStatus.Assumed } outcome
                    && outcome.Assumptions.Contains(Z3Verifier.StringModelAssumption));
            Assert.DoesNotContain(edited.Diagnostics,
                diagnostic => diagnostic.Code == DiagnosticCode.PostconditionProven);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void StringReadOnlyByAnAssertedPathFactDemotesAnIndependentProof()
    {
        var (_, options) = Compile(Source("int:x, string:s", "void", null, """
            if s.Length >= 0
              proof x == x
            """));
        var obligation = Assert.Single(options.ObligationResults!.Obligations,
            item => item.Kind == ObligationKind.ProofObligation);
        Assert.Equal(ProofStatus.Assumed, obligation.Outcome!.Status);
        Assert.Contains(Z3Verifier.StringModelAssumption, obligation.Outcome.Assumptions);
    }

    private static GeneratedRuntime Runtime(CompilationResult result) => GeneratedRuntime.Compile(
        "QueryScope_" + Guid.NewGuid().ToString("N"), result.GeneratedCode, "QueryScope");

    private static (CompilationResult Result, CompilationOptions Options) Compile(
        string source, string? cacheDirectory = null)
    {
        var options = new CompilationOptions
        {
            VerifyContracts = true,
            VerifyRefinements = true,
            Verbose = cacheDirectory != null,
            StatusWriter = TextWriter.Null,
            VerificationCacheOptions = new VerificationCacheOptions
            {
                Enabled = cacheDirectory != null,
                ProjectDirectory = cacheDirectory
            }
        };
        var result = Program.Compile(source, "query-scope.calr", options);
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics.Errors.Select(error => error.Message)));
        return (result, options);
    }

    private static string Source(string parameters, string output, string? postcondition, string body) => $$"""
        module QueryScope QueryScope overflow unchecked
          module QueryScopeModule
            func Compute public ({{parameters}}) → {{output}}
              !
              {{(postcondition == null ? "" : "=> " + postcondition + "\n      ")}}{{body.Replace("\n", "\n      ", StringComparison.Ordinal)}}
        """;
}
