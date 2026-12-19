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
    [Fact]
    public void ConcatLocalIsEstablishedAtProofAndFalseEditStillThrows()
    {
        var source = Source("", "void", null, """
            let string:left = "é"
            let string:text = string.Concat(left, "😀")
            let string:alias = text
            proof alias == "é😀"
            """);
        foreach (var valid in new[] { true, false })
        {
            var (result, options) = Compile(valid ? source : source.Replace("é😀", "e😀", StringComparison.Ordinal));
            var proof = Assert.Single(options.ObligationResults!.Obligations, o => o.Kind == ObligationKind.ProofObligation);
            // The preceding call can throw, so SAT alone is not a reachable counterexample.
            Assert.Equal(valid ? ProofStatus.Proven : ProofStatus.Unsupported, proof.Outcome!.Status);
            if (valid)
            {
                Assert.True(proof.Outcome.ElisionHeld);
                Assert.Contains(proof.Outcome.ModelDependencies, d => d.Form == ProofModelRegistry.EstablishedString);
            }
            using var runtime = Runtime(result);
            Assert.Equal(valid ? RuntimeVerdict.Completed : RuntimeVerdict.GuardFailed,
                runtime.InvokeArguments("Compute", [], out _));
        }
    }

    [Fact]
    public void EveryReturnMustBeEstablishedAndOrdinalIsExact()
    {
        var source = Source("bool:flag, string:s", "string",
            "result.StartsWith(\"é\", System.StringComparison.Ordinal) && result.EndsWith(\"😀\", System.StringComparison.Ordinal)",
            """
            if flag
              return string.Concat("é", "😀")
            else
              return "é😀"
            """);
        var (result, _) = Compile(source);
        Assert.Contains(result.Diagnostics, d => d.Verification is { Status: ProofStatus.Proven, ElisionHeld: true });
        using var runtime = Runtime(result);
        foreach (var flag in new[] { true, false })
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [flag, null], out _));
        foreach (var mode in new[] { "", ", System.StringComparison.OrdinalIgnoreCase" })
        {
            var (excluded, _) = Compile(source.Replace(", System.StringComparison.Ordinal", mode, StringComparison.Ordinal));
            Assert.DoesNotContain(excluded.Diagnostics, d => d.Verification?.Status == ProofStatus.Proven);
        }
        var (mixed, _) = Compile(Source("bool:flag, string:s", "string",
            "!string.IsNullOrEmpty(result) || result == \"\"", "if flag\n  return \"ok\"\nelse\n  return s"));
        Assert.Contains(mixed.Diagnostics, d => d.Verification is { Status: ProofStatus.Assumed } outcome
            && outcome.Assumptions.Contains(Z3Verifier.StringModelAssumption));
        using var failing = Runtime(mixed);
        Assert.Equal(RuntimeVerdict.GuardFailed, failing.InvokeArguments("Compute", [false, null], out _));
    }

    [Theory]
    [InlineData("var string:t = \"ok\"\nreturn t")]
    [InlineData("let string:t = s\nreturn t")]
    [InlineData("return string.Concat(\"\", s)")]
    public void UnestablishedInputsCannotEarnAStringProof(string body)
    {
        var (result, _) = Compile(Source("string:s", "string", "!string.IsNullOrEmpty(result) || result == \"\"", body));
        Assert.Contains(result.Diagnostics, d => d.Verification is { Status: ProofStatus.Assumed or ProofStatus.Unsupported });
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    [Theory]
    [InlineData("var string:t = \"ok\"")]
    [InlineData("let object:t = \"ok\"")]
    public void MutableOrConvertedLocalsCannotBecomeEstablishedThroughSubstitution(string binding)
    {
        var (result, _) = Compile(Source("", "bool", "result", binding + "\nreturn t == t"));
        Assert.Contains(result.Diagnostics, d => d.Verification?.Status == ProofStatus.Unsupported);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
        var (compiled, options) = Compile(Source("", "void", null, binding + "\nproof t == t"));
        Assert.Equal(ProofStatus.Unsupported, Assert.Single(options.ObligationResults!.Obligations,
            o => o.Kind == ObligationKind.ProofObligation).Outcome!.Status);
        Assert.Contains("throw new InvalidOperationException", compiled.GeneratedCode);
    }

    [Theory]
    [InlineData("string?:s", "s", "")]
    [InlineData("Box:b", "b.Text", "  class Box public\n    field string:Text public = \"\"\n")]
    [InlineData("Box<string>:b", "b.Text", "  class Box<T> public\n    field T:Text public\n")]
    public void NullableAndMemberReadsAreNotEstablishment(string parameter, string value, string declaration)
    {
        var source = Source(parameter, "int", $"!string.IsNullOrEmpty({value}) || {value} == \"\"", "return 0")
            .Replace("  module QueryScopeModule", declaration + "  module QueryScopeModule", StringComparison.Ordinal);
        if (parameter.StartsWith("Box<", StringComparison.Ordinal))
            source = source.Replace("\n      !\n", "\n      ! unknown\n", StringComparison.Ordinal);
        var (result, _) = Compile(source);
        Assert.Contains(result.Diagnostics, d => d.Verification is { Status: ProofStatus.Unsupported }
            || d.Verification is { Status: ProofStatus.Assumed } proof
                && proof.Assumptions.Contains(Z3Verifier.StringModelAssumption));
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    [Fact]
    public void GuardEvidenceCannotSurviveReassignmentInEitherChannel()
    {
        const string body = "if s == null\n  throw new System.ArgumentException()\nset s other\n";
        const string claim = "!string.IsNullOrEmpty(s) || s == \"\"";
        foreach (var proof in new[] { false, true })
        {
            var source = Source("string:s, string:other", proof ? "void" : "string",
                proof ? null : claim, body + (proof ? "proof " + claim : "return s"))
                .Replace("\n      !\n", "\n      ! alloc, throw\n", StringComparison.Ordinal);
            var (result, options) = Compile(source);
            if (proof)
                Assert.NotEqual(ProofStatus.Proven, Assert.Single(options.ObligationResults!.Obligations,
                    o => o.Kind == ObligationKind.ProofObligation).Outcome!.Status);
            else
                Assert.DoesNotContain(result.Diagnostics, d => d.Verification?.Status == ProofStatus.Proven);
            using var runtime = Runtime(result);
            Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Compute", ["", null], out _));
        }
    }

    [Fact]
    public void FalseLiteralPredicateIsRefutedAndExecutedInBothChannels()
    {
        var (post, _) = Compile(Source("", "string", "result.Contains(\"e\")", "return \"é\""));
        Assert.Contains(post.Diagnostics, d => d.Verification?.Status == ProofStatus.Refuted);
        using var returned = Runtime(post);
        Assert.Equal(RuntimeVerdict.GuardFailed, returned.InvokeArguments("Compute", [], out _));

        var source = Source("", "void", null, "proof \"é\" == \"e\"");
        var options = new CompilationOptions { VerifyRefinements = true };
        var rejected = Program.Compile(source, "false-proof.calr", options);
        Assert.Contains(rejected.Diagnostics.Errors, d => d.Code == DiagnosticCode.ProofObligationFailed);
        Assert.Equal(ProofStatus.Refuted, Assert.Single(options.ObligationResults!.Obligations,
            o => o.Kind == ObligationKind.ProofObligation).Outcome!.Status);
        var plain = Program.Compile(source, "false-proof.calr", new CompilationOptions());
        Assert.False(plain.HasErrors);
        using var checkedProof = Runtime(plain);
        Assert.Equal(RuntimeVerdict.GuardFailed, checkedProof.InvokeArguments("Compute", [], out _));
    }

    [Fact]
    public void SelectedNullThrowEstablishesOnlyTheFollowingRead()
    {
        const string post = "(!string.IsNullOrEmpty(result)) || (result == \"\")";
        const string guard = "if s == null\n  throw new ArgumentException(\"null\")\n";
        var source = Source("string:s", "string", post, guard + "return s")
            .Replace("\n      !\n", "\n      ! alloc, throw\n", StringComparison.Ordinal);
        var (result, _) = Compile(source);
        var outcome = Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven).Verification!;
        Assert.True(outcome.ElisionHeld);
        Assert.Contains(outcome.ModelDependencies, d => d.Form == ProofModelRegistry.ThrowFallthrough);
        Assert.DoesNotContain(outcome.ModelDependencies, d => d.Form == ProofModelRegistry.EstablishedArrayAllocation);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
        var plain = Program.Compile(source, "guard.calr", new CompilationOptions { VerifyContracts = false });
        Assert.False(plain.HasErrors);
        foreach (var compilation in new[] { plain, result })
        {
            using var runtime = Runtime(compilation);
            Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [null], out var error));
            Assert.Contains("ArgumentException", error);
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [""], out _));
        }

        var proofSource = Source("string:s", "void", null, guard + "proof " + post.Replace("result", "s", StringComparison.Ordinal))
            .Replace("\n      !\n", "\n      ! alloc, throw\n", StringComparison.Ordinal);
        var (proofResult, options) = Compile(proofSource);
        var proof = Assert.Single(options.ObligationResults!.Obligations, o => o.Kind == ObligationKind.ProofObligation);
        Assert.Equal(ProofStatus.Proven, proof.Outcome!.Status);
        Assert.True(proof.Outcome.ElisionHeld);
        Assert.Contains("throw new InvalidOperationException", proofResult.GeneratedCode);
        var (_, reversed) = Compile(proofSource.Replace("s == null", "s != null", StringComparison.Ordinal));
        Assert.DoesNotContain(reversed.ObligationResults!.Obligations, o => o.Outcome?.Status == ProofStatus.Proven);
        var (changed, _) = Compile(source.Replace("s == null", "s != null", StringComparison.Ordinal));
        Assert.DoesNotContain(changed.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven);
        using var failed = Runtime(changed);
        Assert.Equal(RuntimeVerdict.GuardFailed, failed.InvokeArguments("Compute", [null], out _));
    }

    [Fact]
    public void NullFromClrStillFailsTheEchoPostconditionWithAndWithoutVerification()
    {
        var source = Source("string:s", "string", "(!string.IsNullOrEmpty(result)) || (result == \"\")", "return s")
            .Replace("Compute", "Echo", StringComparison.Ordinal);
        var (verified, _) = Compile(source);
        Assert.Contains(verified.Diagnostics, d => d.Verification is { Status: ProofStatus.Assumed } outcome
            && outcome.Assumptions.Contains(Z3Verifier.StringModelAssumption));
        var plain = Program.Compile(source, "echo.calr", new CompilationOptions { VerifyContracts = false });
        Assert.False(plain.HasErrors);
        foreach (var compilation in new[] { plain, verified })
        {
            using var runtime = Runtime(compilation);
            Assert.Equal(RuntimeVerdict.GuardFailed, runtime.InvokeArguments("Echo", [null], out var detail));
            Assert.Contains("ContractViolationException", detail);
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Echo", [""], out _));
        }
    }

    [Theory]
    [InlineData("return \"é😀\"")]
    [InlineData("let string:text = \"é😀\"\nlet string:alias = text\nreturn alias")]
    public void EstablishedStringPredicatesKeepTheirGuardAcrossCacheAndSourceChanges(string body)
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var source = Source("string:s", "string", "result == \"é😀\"", body);
            for (var i = 0; i < 2; i++)
            {
                var (result, _) = Compile(source, directory);
                Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats
                    && d.Message.Contains(i == 0 ? "1 misses" : "1 hits", StringComparison.Ordinal));
                var outcome = Assert.Single(result.Diagnostics,
                    d => d.Code == DiagnosticCode.PostconditionProven).Verification!;
                Assert.True(outcome.ElisionHeld);
                Assert.Contains(outcome.ModelDependencies, d => d.Form == ProofModelRegistry.EstablishedString);
                Assert.Contains("ContractViolationException", result.GeneratedCode);
                using var runtime = Runtime(result);
                Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", ["other"], out _, out var value));
                Assert.Equal("é😀", value);
            }
            var (edited, _) = Compile(source.Replace("result == \"é😀\"", "result == \"e😀\"", StringComparison.Ordinal), directory);
            Assert.Contains(edited.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats
                && d.Message.Contains("1 misses", StringComparison.Ordinal));
            Assert.DoesNotContain(edited.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven);
            using var failing = Runtime(edited);
            Assert.Equal(RuntimeVerdict.GuardFailed, failing.InvokeArguments("Compute", ["other"], out _, out _));
            var (tainted, _) = Compile(source.Replace("\"é😀\"", "s", StringComparison.Ordinal)
                .Replace("result == s", "result == \"é😀\"", StringComparison.Ordinal), directory);
            Assert.Contains(tainted.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats
                && d.Message.Contains("1 misses", StringComparison.Ordinal));
            Assert.DoesNotContain(tainted.Diagnostics, d => d.Verification?.Status == ProofStatus.Proven);
            var (oblivious, _) = Compile(source.Replace("overflow unchecked", "overflow unchecked nullable oblivious",
                StringComparison.Ordinal), directory);
            Assert.Contains(oblivious.Diagnostics, d => d.Verification is { Status: ProofStatus.Assumed } proof
                && proof.Assumptions.Contains(Z3Verifier.StringModelAssumption));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LiteralProofIsHeldButCountAndMixedSourcesStillRequireTheStringModel()
    {
        var (result, options) = Compile(Source("", "void", null, "proof \"é\" == \"é\""));
        var proof = Assert.Single(options.ObligationResults!.Obligations, o => o.Kind == ObligationKind.ProofObligation);
        Assert.Equal(ProofStatus.Proven, proof.Outcome!.Status);
        Assert.True(proof.Outcome.ElisionHeld);
        Assert.Contains("throw new InvalidOperationException", result.GeneratedCode);
        foreach (var post in new[] { "result.Length == 3", "result == \"é😀\" && s == s",
            "result.IndexOf(\"😀\", System.StringComparison.Ordinal) == 1",
            "result.Substring(1) == \"😀\"", "result.Substring(0, 1) == \"é\"" })
        {
            var (mixed, _) = Compile(Source("string:s", "string", post, "return \"é😀\""));
            Assert.Contains(mixed.Diagnostics, d => d.Verification is { Status: ProofStatus.Assumed } outcome
                && outcome.Assumptions.Contains(Z3Verifier.StringModelAssumption));
        }
    }

    private static string ArraySource(string body, string? post = null) =>
        Source("int[]:s", "int", post, body)
            .Replace("\n      !\n", "\n      ! alloc, throw\n", StringComparison.Ordinal);

    [Theory]
    [InlineData("int[]:s", "s.Length", "", ProofStatus.Assumed)]
    [InlineData("int[]?:s", "s.Length", "", ProofStatus.Unsupported)]
    [InlineData("Box:b", "b.Items.Length", "  class Box public\n    field int[]:Items public\n", ProofStatus.Unsupported)]
    [InlineData("System.Collections.Generic.List<int>:s", "s.Count", "", ProofStatus.Assumed)]
    public void UnguardedLengthsCannotLoseTheirRuntimeCheck(
        string parameter, string length, string declaration, ProofStatus expected)
    {
        var source = Source(parameter, "int", $"{length} >= 0", "return 0")
            .Replace("  module QueryScopeModule", declaration + "  module QueryScopeModule", StringComparison.Ordinal);
        var (result, _) = Compile(source);
        var outcome = Assert.Single(result.Diagnostics, d => d.Verification?.Status == expected).Verification!;
        if (expected == ProofStatus.Assumed)
            Assert.Contains(Z3Verifier.NullableReferenceModelAssumption, outcome.Assumptions);
        Assert.Contains("ContractViolationException", result.GeneratedCode);
    }

    [Fact]
    public void GuardedLengthKeepsThePostconditionAndBypassesSyntaxOnlyCache()
    {
        var source = ArraySource("""
            if s == null
              throw new ArgumentException("null")
            return s.Length
            """, "result == s.Length");
        var cache = Directory.CreateTempSubdirectory();
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (result, _) = Compile(source, cache.FullName);
                Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats);
                var proof = Assert.Single(result.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven).Verification!;
                Assert.True(proof.ElisionHeld);
                Assert.Contains(proof.ModelDependencies, d => d.Form == ProofModelRegistry.ThrowFallthrough);
                Assert.DoesNotContain(proof.ModelDependencies, d => d.Form == ProofModelRegistry.EstablishedArrayAllocation);
                Assert.Contains("ContractViolationException", result.GeneratedCode);
            }
            var (falseLength, _) = Compile(source.Replace("result == s.Length", "result > 0"), cache.FullName);
            var refutation = Assert.Single(falseLength.Diagnostics, d => d.Verification?.Status == ProofStatus.Refuted);
            var model = refutation.Verification!.Counterexample!.Bindings;
            Assert.Contains(model, b => b.Name == "result" && b.Value == "0");
            Assert.DoesNotContain(model, b => b.Name.Contains('$'));
            var (mixed, _) = Compile(source.Replace("int[]:s", "int[]:s, int[]:other")
                .Replace("=> result == s.Length", "=> result == s.Length && other.Length >= 0"), cache.FullName);
            Assert.Contains(mixed.Diagnostics, d => d.Verification is { Status: ProofStatus.Assumed } proof
                && proof.Assumptions.Contains(Z3Verifier.NullableReferenceModelAssumption));
            foreach (var edit in new[]
            {
                source.Replace("s == null", "s != null"),
                source.Replace("overflow unchecked", "overflow unchecked nullable oblivious"),
                source.Replace("return s.Length", "set s new int[0]\n      return s.Length")
            })
            {
                var (result, _) = Compile(edit, cache.FullName);
                Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.VerificationCacheStats
                    && d.Message.Contains("1 hits", StringComparison.Ordinal));
                Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.PostconditionProven);
            }
        }
        finally
        {
            cache.Delete(recursive: true);
        }
    }

    [Fact]
    public void GuardedIndexRequiresAnIndependentBoundOnTheSameArray()
    {
        var source = ArraySource("""
            if s == null
              throw new ArgumentException("null")
            if s.Length > 0
              return s[0]
            return 0
            """);
        var cache = Directory.CreateTempSubdirectory();
        try
        {
            ProofOutcome Bounds(string input) => Assert.Single(Compile(input, cache.FullName).Options
                .ObligationResults!.Obligations, o => o.Kind == ObligationKind.IndexBounds).Outcome!;
            var proof = Bounds(source);
            Assert.Equal(ProofStatus.Proven, proof.Status);
            Assert.True(proof.ElisionHeld);
            Assert.Contains(proof.ModelDependencies, d => d.Form == ProofModelRegistry.ThrowFallthrough);
            foreach (var edit in new[]
            {
                source.Replace("s == null", "s != null"),
                source.Replace("overflow unchecked", "overflow unchecked nullable oblivious"),
                source.Replace("s.Length > 0", "s.Length >= 0"),
                source.Replace("int[]:s", "int[]:s, int[]:other").Replace("s.Length", "other.Length"),
                source.Replace("s[0]", "s[1]"),
                source.Replace("if s.Length", "set s new int[0]\n      if s.Length")
            })
                Assert.NotEqual(ProofStatus.Proven, Bounds(edit).Status);
        }
        finally
        {
            cache.Delete(recursive: true);
        }
    }

    [Fact]
    public void FreshIndexUsesOnlyTheImmediateAllocation()
    {
        var source = ArraySource("let int[]:items = new int[2]\nreturn items[1]");
        var cache = Directory.CreateTempSubdirectory();
        try
        {
            ProofOutcome Bounds(string input) => Assert.Single(Compile(input, cache.FullName).Options
                .ObligationResults!.Obligations, o => o.Kind == ObligationKind.IndexBounds).Outcome!;
            foreach (var input in new[] { source, source.Replace("new int[2]", "new int[]{3, 4}") })
            {
                var proof = Bounds(input);
                Assert.Equal(ProofStatus.Proven, proof.Status);
                Assert.True(proof.ElisionHeld);
                Assert.Contains(proof.ModelDependencies, d => d.Form == ProofModelRegistry.EstablishedArrayAllocation);
            }
            foreach (var edit in new[] { source.Replace("let ", "var "),
                source.Replace("overflow unchecked", "overflow unchecked nullable oblivious") })
            {
                var outcome = Bounds(edit);
                Assert.Equal(ProofStatus.Assumed, outcome.Status);
                Assert.Contains(Z3Verifier.NullableReferenceModelAssumption, outcome.Assumptions);
            }
            Assert.NotEqual(ProofStatus.Proven, Bounds(source.Replace("[2]", "[1]")).Status);
            Assert.NotEqual(ProofStatus.Proven, Bounds(source.Replace("let ", "var ")
                .Replace("return items", "set items new int[1]\n      return items")).Status);
        }
        finally
        {
            cache.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ArrayGuardsAndCounterexamplesAgreeWithClr(bool verify)
    {
        const string guard = "if s == null\n  throw new ArgumentException(\"null\")\n";
        GeneratedRuntime Build(string body, string? post = null)
        {
            var compilation = Program.Compile(ArraySource(body, post), "array.calr",
                new CompilationOptions { VerifyContracts = verify, VerifyRefinements = verify });
            Assert.False(compilation.HasErrors);
            return Runtime(compilation);
        }
        using var length = Build(guard + "return s.Length", "result == s.Length");
        using var index = Build(guard + "if s.Length > 0\n  return s[0]\nreturn 0");
        foreach (var runtime in new[] { length, index })
        {
            Assert.Equal(RuntimeVerdict.RuntimeError, runtime.InvokeArguments("Compute", [null], out var error));
            Assert.Contains("ArgumentException", error);
            Assert.Equal(RuntimeVerdict.Completed, runtime.InvokeArguments("Compute", [Array.Empty<int>()], out _, out var empty));
            Assert.Equal(0, empty);
        }
        Assert.Equal(RuntimeVerdict.Completed, index.InvokeArguments("Compute", [new[] { 7 }], out _, out var first));
        Assert.Equal(7, first);
        using var fresh = Build("let int[]:items = new int[]{3, 4}\nreturn items[1]");
        Assert.Equal(RuntimeVerdict.Completed, fresh.InvokeArguments("Compute", [null], out _, out var value));
        Assert.Equal(4, value);
        using var shortArray = Build("let int[]:items = new int[1]\nreturn items[1]");
        Assert.Equal(RuntimeVerdict.RuntimeError, shortArray.InvokeArguments("Compute", [null], out var bounds));
        Assert.Contains("IndexOutOfRangeException", bounds);
        using var wrong = Build(guard + "return s.Length", "result > 0");
        Assert.Equal(RuntimeVerdict.GuardFailed, wrong.InvokeArguments("Compute", [Array.Empty<int>()], out _));
        using var unsafeRead = Build(guard + "if s.Length > 0\n  return s[1]\nreturn 0");
        Assert.Equal(RuntimeVerdict.RuntimeError, unsafeRead.InvokeArguments("Compute", [new[] { 7 }], out var detail));
        Assert.Contains("IndexOutOfRangeException", detail);
    }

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
