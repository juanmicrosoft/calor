using System.CommandLine;
using System.Text.Json;
using Calor.Compiler;
using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Commands;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Mcp;
using Calor.Compiler.Mcp.Tools;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Obligations;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using Calor.Verification.Tests.VerifierRuntimeDifferential;
using Xunit;
using ContractVerificationResult = Calor.Compiler.Verification.Z3.ContractVerificationResult;

namespace Calor.Verification.Tests;

public sealed class ProofModelElisionHoldTests
{
    private const string Source = """
        module Hold Hold
          module HoldModule
            func Identity public (int:x) → int
              !
              => result == x
              return x
        """;

    [Theory]
    [InlineData(ContractMode.Debug)]
    [InlineData(ContractMode.Release)]
    public async Task CachedModelDependencyKeepsTheGuardAndReportsTheHold(ContractMode mode)
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-model-hold-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "hold.calr");
            var options = Options(mode);
            var original = Program.Compile(Source, path, options);
            AssertClean(original);
            var method = Assert.Single(Assert.Single(original.Ast!.Classes).Methods);
            var functionResult = Assert.Single(options.VerificationResults!.Functions);
            var originalProof = Assert.Single(functionResult.PostconditionResults);
            Assert.Equal(ProofStatus.Proven, originalProof.EffectiveOutcome.Status);
            var heldProof = ContractVerificationResult.FromOutcome(
                originalProof.EffectiveOutcome.WithModelDependencies([ProofModelRegistry.ScalarSsa]));
            var cacheOptions = new VerificationCacheOptions { Enabled = true, ProjectDirectory = directory };
            using (var cache = new VerificationCache(
                cacheOptions, 5000,
                $"{ContractTranslator.BuildUserTypeRegistryCacheScope(ContractTranslator.BuildUserTypeRegistry(original.Ast))}|overflow={original.Ast.ShouldCheckIntegerOverflow()}|array-establishment={!original.Ast.HasObliviousNullability()}"))
            {
                cache.CachePostconditionResult(
                    method.Parameters.Select(parameter => (parameter.Name, parameter.TypeName)).ToList(),
                    "int", [], Assert.Single(method.Postconditions), method.Body, heldProof);
                Assert.Equal(1, cache.GetStatistics().Writes);
            }

            var cached = Program.Compile(Source, path, Options(mode, cacheOptions));
            AssertClean(cached);
            var diagnostic = Assert.Single(cached.Diagnostics, item => item.Code == DiagnosticCode.PostconditionProven);
            Assert.Contains("proven (elision held)", diagnostic.Message);
            var outcome = Assert.IsType<ProofOutcome>(diagnostic.Verification);
            Assert.Equal(ProofStatus.Proven, outcome.Status);
            Assert.True(outcome.ElisionHeld);
            Assert.Contains("ContractViolationException", cached.GeneratedCode);
            Assert.DoesNotContain("// PROVEN: Postcondition", cached.GeneratedCode);
            var payload = DiagnosticEnvelope.Build(diagnostic).Verification!;
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Contains("\"status\":\"proven\"", json);
            Assert.Contains("\"displayStatus\":\"proven (elision held)\"", json);
            Assert.Contains("\"elisionHeld\":true", json);
            Assert.Equal(ProofModelRegistry.ScalarSsa, Assert.Single(payload.ModelDependencies!).Form);

            File.WriteAllText(path, Source);
            var report = Path.Combine(directory, "report.txt");
            Assert.Equal(0, await VerifyCommand.Create().Parse([path, "--output", report]).InvokeAsync());
            Assert.Contains("[OK] Postcondition 0: proven (elision held)", File.ReadAllText(report));
            Assert.Equal(0, await VerifyCommand.Create().Parse([path, "--format", "json", "--output", report]).InvokeAsync());
            using var cli = JsonDocument.Parse(File.ReadAllText(report));
            AssertHeld(cli.RootElement.GetProperty("data").GetProperty("files")[0]
                .GetProperty("functions")[0].GetProperty("contracts")[0]);

            var counts = new VerifyTool.ProofStatusCountsOutput();
            var response = McpToolResult.Json(VerifyTool.BuildContractOutput("postcondition", 0, heldProof, counts));
            using var mcp = JsonDocument.Parse(Assert.Single(response.Content).Text!);
            AssertHeld(mcp.RootElement);
            Assert.Equal(1, counts.Proven);

            using var runtime = GeneratedRuntime.Compile(
                "ModelHold_" + Guid.NewGuid().ToString("N"), cached.GeneratedCode, "Hold");
            Assert.Equal(RuntimeVerdict.Completed, runtime.Invoke("Identity", ["i32"], out var detail));
            Assert.Null(detail);

            var edited = Program.Compile(Source.Replace("return x", "return 0", StringComparison.Ordinal),
                path, Options(mode, cacheOptions));
            AssertClean(edited);
            Assert.Contains(edited.Diagnostics, item =>
                item.Code == DiagnosticCode.PostconditionMayBeViolated
                && item.Verification?.Status == ProofStatus.Refuted);
            Assert.Contains("ContractViolationException", edited.GeneratedCode);

            var oldEntry = VerificationCacheEntry.FromResult(heldProof, "hash", null);
            oldEntry.Version = "1.25";
            oldEntry.ProofModelForms = null;
            Assert.False(oldEntry.IsValidFor(null));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void AssertHeld(JsonElement contract)
    {
        Assert.Equal("proven", contract.GetProperty("status").GetString());
        Assert.Equal("proven (elision held)", contract.GetProperty("displayStatus").GetString());
        Assert.True(contract.GetProperty("elisionHeld").GetBoolean());
        Assert.Equal(ProofModelRegistry.ScalarSsa, contract.GetProperty("modelDependencies")[0].GetProperty("form").GetString());
    }

    [Fact]
    public async Task RealScalarProofReportsHoldInObligationTextAndJson()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "hold.calr");
            File.WriteAllText(path, """
                module Hold Hold overflow unchecked
                  func Increment public (int:x) → void
                    !
                    var int:m = x
                    set m m + 1
                    proof m == x + 1
                """);
            var report = Path.Combine(directory.FullName, "report.txt");
            Assert.Equal(0, await VerifyCommand.Create().Parse([path, "--obligations", "--output", report]).InvokeAsync());
            Assert.Contains("proven (elision held) guard=emitted vacuous=False", File.ReadAllText(report));
            Assert.Equal(0, await VerifyCommand.Create().Parse(
                [path, "--obligations", "--format", "json", "--output", report]).InvokeAsync());
            using var json = JsonDocument.Parse(File.ReadAllText(report));
            AssertHeld(Assert.Single(json.RootElement.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == DiagnosticCode.ProofObligationDischarged)
                .GetProperty("verification"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void RefinementWriteKeepsGuardUntilApprovedAndAged()
    {
        var options = Options(ContractMode.Debug);
        var compilation = Program.Compile("""
            module Hold
              func Reset public (int:x | (# > 0)) → int
                !
                set x 1
                return x
            """, "hold.calr", options);
        AssertClean(compilation);
        var write = Assert.Single(options.ObligationResults!.Obligations, o => o.Kind == ObligationKind.Subtype);
        Assert.Equal(ObligationStatus.Discharged, write.Status);
        string Emit() => new CSharpEmitter(ContractMode.Debug, options.VerificationResults, null,
            options.ObligationResults).Emit(compilation.Ast!);
        write.ApplyOutcome(write.Outcome!.WithModelDependencies([ProofModelRegistry.ScalarSsa]));
        Assert.Contains("Value violates", Emit());
        var aged = new ProofModelRegistry(new Version(0, 36),
            [new ProofModelForm(ProofModelRegistry.ScalarSsa, new Version(0, 35), true)]);
        write.ApplyOutcome(write.Outcome!.WithModelDependencies([], aged));
        Assert.DoesNotContain("Value violates", Emit());
    }

    [Theory]
    [InlineData(35, true, true)]
    [InlineData(36, false, true)]
    [InlineData(36, true, false)]
    public void OnlyAnApprovedFormFromAnEarlierMilestoneCanElide(
        int milestone, bool approval, bool held)
    {
        var options = Options(ContractMode.Debug);
        var compilation = Program.Compile(Source, "hold.calr", options);
        AssertClean(compilation);
        var function = Assert.Single(options.VerificationResults!.Functions);
        var registry = new ProofModelRegistry(
            new Version(0, milestone),
            [new ProofModelForm(ProofModelRegistry.ScalarSsa, new Version(0, 35), approval)]);
        var outcome = Assert.Single(function.PostconditionResults).EffectiveOutcome
            .WithModelDependencies([ProofModelRegistry.ScalarSsa], registry);
        var verification = new ModuleVerificationResult(
            [function with { PostconditionResults = [ContractVerificationResult.FromOutcome(outcome)] }]);
        var emitter = new CSharpEmitter(ContractMode.Debug, verification);
        var code = emitter.Emit(compilation.Ast!);
        Assert.Equal(held, outcome.ElisionHeld);
        Assert.Equal(held, code.Contains("ContractViolationException", StringComparison.Ordinal));
        Assert.Equal(!held, code.Contains("// PROVEN: Postcondition", StringComparison.Ordinal));

        emitter = new CSharpEmitter(ContractMode.Debug, verification) { ElideProvenGuards = false };
        Assert.Contains("ContractViolationException", emitter.Emit(compilation.Ast!));

        // A persisted approval snapshot cannot override the live registry.
        var entry = VerificationCacheEntry.FromResult(
            ContractVerificationResult.FromOutcome(outcome), "hash", null);
        var roundTrip = JsonSerializer.Deserialize<VerificationCacheEntry>(JsonSerializer.Serialize(entry))!;
        Assert.True(roundTrip.ToResult().EffectiveOutcome.ElisionHeld);
    }

    [Fact]
    public void UnknownAndTransitiveModelDependenciesFailClosedWithoutChangingTheVerdict()
    {
        var options = Options(ContractMode.Debug);
        var compilation = Program.Compile(Source, "hold.calr", options);
        AssertClean(compilation);
        var original = Assert.Single(Assert.Single(options.VerificationResults!.Functions).PostconditionResults)
            .EffectiveOutcome;
        var modeled = original.WithModelDependencies(["future-form", ProofModelRegistry.ScalarSsa])
            .WithModelDependencies([ProofModelRegistry.ScalarSsa]);
        Assert.Equal(ProofStatus.Proven, modeled.Status);
        Assert.True(modeled.ElisionHeld);
        Assert.Equal(["future-form", ProofModelRegistry.ScalarSsa], modeled.ModelDependencies.Select(model => model.Form));
        Assert.Null(Assert.Single(modeled.ModelDependencies, model => model.Form == "future-form").IntroducedIn);
        Assert.Null(DiagnosticEnvelope.BuildVerification(original)!.ElisionHeld);
    }

    [Theory]
    [InlineData(ObligationAction.Ignore)]
    [InlineData(ObligationAction.WarnOnly)]
    [InlineData(ObligationAction.Error)]
    public void ExplicitProofGuardUsesTheSameHoldAsPostconditions(ObligationAction dischargedAction)
    {
        var options = Options(ContractMode.Debug);
        var compilation = Program.Compile(
            Source.Replace("return x", "proof x == x\n      return x", StringComparison.Ordinal),
            "hold.calr", options);
        AssertClean(compilation);
        var obligation = Assert.Single(options.ObligationResults!.Obligations,
            item => item.Kind == ObligationKind.ProofObligation);
        Assert.Equal(ObligationStatus.Discharged, obligation.Status);
        obligation.ApplyOutcome(obligation.Outcome!.WithModelDependencies([ProofModelRegistry.ScalarSsa]));
        var policy = new ObligationPolicy { Discharged = dischargedAction };
        Assert.Equal(dischargedAction switch
        {
            ObligationAction.Ignore => ObligationAction.AlwaysGuard,
            ObligationAction.WarnOnly => ObligationAction.WarnAndGuard,
            _ => dischargedAction
        }, policy.GetAction(obligation));
        var emitter = new CSharpEmitter(
            ContractMode.Debug, options.VerificationResults, null, options.ObligationResults,
            obligationPolicy: policy);
        var code = emitter.Emit(compilation.Ast!);
        Assert.Contains("throw new InvalidOperationException", code);
        Assert.DoesNotContain("// PROVEN: proof obligation", code);
        Assert.Contains("// PROVEN: proof obligation", compilation.GeneratedCode);
        using var runtime = GeneratedRuntime.Compile(
            "ProofHold_" + Guid.NewGuid().ToString("N"), code, "Hold");
        Assert.Equal(RuntimeVerdict.Completed, runtime.Invoke("Identity", ["i32"], out _));
    }

    private static CompilationOptions Options(ContractMode mode, VerificationCacheOptions? cache = null) => new()
    {
        VerifyContracts = true,
        VerifyRefinements = true,
        ContractMode = mode,
        VerificationTimeoutMs = 5000,
        StatusWriter = TextWriter.Null,
        VerificationCacheOptions = cache ?? new VerificationCacheOptions { Enabled = false }
    };

    private static void AssertClean(CompilationResult result) =>
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics.Errors.Select(error => error.Message)));
}
