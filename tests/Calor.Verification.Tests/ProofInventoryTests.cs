using System.Text;
using System.Text.Json;
using Calor.Compiler;
using Calor.Compiler.Effects;
using Calor.Compiler.Effects.Manifests;
using Calor.Compiler.Reporting;
using Calor.Compiler.Verification.Z3.Cache;
using Xunit;
using Inventory = Calor.Compiler.Reporting.ProofInventory;

namespace Calor.Verification.Tests;

public sealed class ProofInventoryTests
{
    private static ProofFile Measure(string source, bool elide = true, bool omitControl = false)
    {
        var loader = new ManifestLoader();
        CompilationOptions Options(bool enabled, ManifestLoader manifests) => new()
        {
            VerifyContracts = true, VerifyRefinements = true, ElideProvenGuards = enabled,
            VerificationCacheOptions = new VerificationCacheOptions { Enabled = false },
            Context = new CompilationContext { SharedEffectResolver = new EffectResolver(manifests) }
        };
        var options = Options(elide, loader);
        var result = Program.Compile(source, "test.calr", options);
        var forced = omitControl ? null : Program.Compile(source, "test.calr", Options(false, new())).GeneratedCode;
        var bytes = Encoding.UTF8.GetBytes(source);
        var report = ProofObservations.Read(new("test.calr", "test.calr", Inventory.Digest(bytes), "", "", ""),
            bytes.Length, source, options, result, loader, forced);
        if (!omitControl) Assert.Empty(report.ObservationErrors);
        return report;
    }

    [Fact]
    public void NoContracts_ArrayAccessStillReachesObligationChannel()
    {
        var file = Measure("""
            module Test
              func Read public (int[]:a, int:i) → int
                !
                return a[i]
            """);
        var site = Assert.Single(file.Sites);
        Assert.Equal(("IndexBounds", "refuted", "none"), (site.Kind, site.Status, site.Guard));
        Assert.Equal("Calor1121", file.FirstError);
        Assert.True(file.Verified);
        Assert.NotEmpty(file.Manifests);
    }

    [Fact]
    public void CallsAreCountedOnceApartFromWritesAndEntrySatisfiability()
    {
        var file = Measure("""
            module Test
              class Box public
                func M private (int:v | (# > 0)) → int
                  set v 1
                  return v
                func Probe public (int:x) → int
                  ! mut
                  return this.M(x)
                func Local private () → int
                  let y = 1
                  return this.M(y)
            """);
        Assert.True(file.Verified);
        Assert.Equal("Calor1121", file.FirstError);
        var counts = Inventory.Count([file]);
        Assert.Equal(2, counts.ByKind["CallSite"]);
        Assert.Equal(1, counts.ByKind["Subtype"]);
        Assert.Equal(1, counts.RefinementSatisfiability["satisfiable"]);
        Assert.Equal(4, counts.Total);
        Assert.Equal(["refuted", "unsupported"], file.Sites.Where(s => s.Kind == "CallSite" && s.Guard == "none")
            .Select(s => s.Status));
    }

    [Fact]
    public void RefutedProofOnly_IsNotLostToCompilationFailure()
    {
        var file = Measure("""
            module Test
              func Check public (int:x) → void
                !
                proof (x > 0)
            """);
        Assert.Equal("Calor1140", file.FirstError);
        Assert.True(file.Verified);
        var site = Assert.Single(file.Sites);
        Assert.Equal(("refuted", "emitted"), (site.Status, site.Guard));
        Assert.Equal(1, Inventory.Count([file]).Status["refuted"]);
    }

    [Fact]
    public void MixedSites_PreserveSatBoundaryVacuityAndObservedElision()
    {
        const string source = """
            module Test
              func Positive public (int:x | (# > 0)) → int
                !
                => result > 0
                => result < 10
                return x
              func Impossible public (int:x | ((# > 0) && (# < 0))) → int
                !
                => result == 1
                return x
              func NoContracts public () → int
                !
                return 0
            """;
        var file = Measure(source);
        var counts = Inventory.Count([file]);
        Assert.Equal(5, counts.Total);
        Assert.Equal(8, counts.Status.Count);
        Assert.Equal(counts.Total, counts.Status.Values.Sum());
        Assert.Equal(1, counts.RefinementSatisfiability["satisfiable"]);
        Assert.Equal(1, counts.RefinementSatisfiability["unsatisfiable"]);
        Assert.Equal(2, counts.GuardByStatus["runtime-only"]["emitted"]);
        Assert.Equal(1, counts.GuardByStatus["proven"]["elided"]);
        Assert.Equal(1, counts.GuardByStatus["refuted"]["emitted"]);
        Assert.Equal("emitted", Assert.Single(file.Sites, s => s.IsVacuous).Guard);
        Assert.Contains(file.Declarations!, d => d.Name == "NoContracts" && d.Postconditions == 0);
        Assert.Equal(2, Inventory.Count([Measure(source, elide: false)]).GuardByStatus["proven"]["emitted"]);
        Assert.NotEmpty(Measure(source, omitControl: true).ObservationErrors);
    }

    [Fact]
    public void MethodAssumptionsAndUnsupportedReasons_AreNotFoldedIntoUnknown()
    {
        var file = Measure("""
            module Test
              class Calc public
                func Count public (int[]:arr) → int
                  !
                  => result >= 0
                  return arr.Length
                func Local public () → int
                  !
                  => result == 1
                  var int:m = 1
                  while m < 1
                    set m m + 1
                  return m
            """);
        var counts = Inventory.Count([file]);
        Assert.Equal(1, counts.AssumedByAssumption["reference-model"]);
        Assert.Equal(1, counts.GuardByStatus["assumed"]["emitted"]);
        Assert.Equal(1, counts.UnsupportedByReason[Assert.Single(file.Sites, s => s.Status == "unsupported").Reason!]);
    }

    [Fact]
    public void ArtifactIdentity_FollowsGeneratedGuardPolicyNotOnlySourceIdentity()
    {
        const string source = """
            module Test
              func Identity public (int:x) → int
                !
                => result == x
                return x
            """;
        var elided = Measure(source);
        var guarded = Measure(source, elide: false);
        var compilation = Program.Compile(source, "test.calr", new CompilationOptions
        {
            VerifyContracts = true,
            VerifyRefinements = true,
            ElideProvenGuards = false,
            VerificationCacheOptions = new VerificationCacheOptions { Enabled = false }
        });

        Assert.False(compilation.HasErrors);
        Assert.Equal(elided.Input.Sha256, guarded.Input.Sha256);
        Assert.NotEqual(elided.GeneratedSha256, guarded.GeneratedSha256);
        Assert.Equal(Inventory.Digest(Encoding.UTF8.GetBytes(compilation.GeneratedCode)), guarded.GeneratedSha256);
        Assert.Equal(("proven", "elided"), (Assert.Single(elided.Sites).Status, Assert.Single(elided.Sites).Guard));
        Assert.Equal(("proven", "emitted"), (Assert.Single(guarded.Sites).Status, Assert.Single(guarded.Sites).Guard));
    }

    [Fact]
    public void ParseFailure_DoesNotLookLikeTwoEmptyResultSets()
    {
        var file = Measure("not a module");
        Assert.False(file.Verified);
        Assert.False(file.ContractsReached);
        Assert.False(file.ObligationsReached);
        Assert.NotNull(file.FirstError);
        Assert.Null(file.GeneratedSha256);
    }

    [Theory]
    [InlineData("unlocked")]
    [InlineData("locked")]
    [InlineData("violated")]
    public void ProjectionPreservesClassifierFixtureWithoutCertifyingIt(string state)
    {
        var fixture = new ProofTrustRoots(state, ["fixture-reason"]);
        var report = new Inventory([], fixture, "test", "", null, "", new Dictionary<string, object?>(), []);
        var output = JsonSerializer.SerializeToElement(report, JsonSerializerOptions.Web);
        Assert.Equal(state, output.GetProperty("trustRoots").GetProperty("state").GetString());
        Assert.Equal("fixture-reason", output.GetProperty("trustRoots").GetProperty("reasonCodes")[0].GetString());
        Assert.False(report.Complete);
    }
}
