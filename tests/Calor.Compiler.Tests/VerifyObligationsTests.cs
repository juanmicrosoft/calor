using System.Text.Json;
using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Commands;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Reporting;
using Calor.Compiler.Verification.Obligations;
using Xunit;

namespace Calor.Compiler.Tests;

public sealed class VerifyObligationsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("verify-obligations-");
    private const string Clean = """
        module Test
          func Identity public (int:x | (# > 0)) → int
            !
            => result > 0
            return x
        """;

    public void Dispose() => _root.Delete(true);

    private string Write(string source, string name = "test.calr")
    {
        var file = Path.Combine(_root.FullName, name);
        File.WriteAllText(file, source);
        return file;
    }

    private (int ExitCode, string StdOut, string StdErr) Run(params string[] args)
        => CliTestHarness.RunCli(_root.FullName, args);

    private JsonElement Strict(string source, int expected)
    {
        var run = Run("verify", Write(source), "--obligations", "--strict", "--format", "json");
        Assert.True(run.ExitCode == expected, $"{run.ExitCode}: {run.StdErr}\n{run.StdOut}");
        using var json = JsonDocument.Parse(run.StdOut);
        var report = json.RootElement.GetProperty("data").GetProperty("obligations");
        Assert.Equal(expected, report.GetProperty("exitCode").GetInt32());
        Assert.Equal(expected == 0, report.GetProperty("complete").GetBoolean());
        return report.Clone();
    }

    [Fact]
    public void WrittenLoopProofRequiresAllThreeNonVacuousChecks()
    {
        const string source = """
            module Test
              func Probe public () → int
                !
                => result == 3
                var int:n = 0
                while n < 3
                  invariant n >= 0 && n <= 3
                  set n n + 1
                return n
            """;
        var sites = Strict(source, 0).GetProperty("files")[0].GetProperty("evidence")
            .GetProperty("sites").EnumerateArray().ToArray();
        Assert.Equal(["LoopEntry", "LoopPreservation", "Postcondition"],
            sites.Select(s => s.GetProperty("kind").GetString()).Order());
        Assert.All(sites, s => Assert.Equal("emitted", s.GetProperty("guard").GetString()));
        Strict(source.Replace("n < 3", "n < 0"), 3);
        Strict(source.Replace("n + 1", "n + 2"), 1);
        Strict(source.Replace("=> result == 3", ""), 3);
    }

    [Fact]
    public void WrittenLoopInvariant_IsGuardedButIncomplete()
    {
        const string source = """
            module Test
              func Probe public (int:n) → int
                !
                while n > 0
                  invariant n >= 0
                  set n n - 1
                return n
            """;
        var report = Strict(source, 3);
        var evidence = report.GetProperty("files")[0].GetProperty("evidence");
        var site = Assert.Single(evidence.GetProperty("sites").EnumerateArray());
        Assert.Equal("LoopInvariant", site.GetProperty("kind").GetString());
        Assert.Equal("unsupported", site.GetProperty("status").GetString());
        Assert.Equal("emitted", site.GetProperty("guard").GetString());
        var normal = Run("verify", Write(source), "--format", "json");
        Assert.Equal(0, normal.ExitCode);
        Assert.Contains("loop-invariant", normal.StdOut);
    }

    [Fact]
    public void BothChannels_KeepGuardsAndBindEvidenceToPhysicalBytes()
    {
        var report = Strict(Clean, 0);
        var counts = report.GetProperty("counts");
        Assert.Equal(2, counts.GetProperty("total").GetInt32());
        Assert.Equal(1, counts.GetProperty("status").GetProperty("proven").GetInt32());
        Assert.Equal(1, counts.GetProperty("refinementSatisfiability").GetProperty("satisfiable").GetInt32());
        var file = report.GetProperty("files")[0].GetProperty("evidence");
        var path = file.GetProperty("input").GetProperty("path").GetString()!;
        Assert.Equal(ProofInventory.Digest(File.ReadAllBytes(path)), file.GetProperty("input").GetProperty("sha256").GetString());
        var text = Run("verify", path, "--obligations", "--strict");
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("contract Postcondition", text.StdOut);
        Assert.Contains("obligation RefinementEntry", text.StdOut);
        Assert.Contains("runtime-only guard=emitted", text.StdOut);
        Assert.Contains("proven guard=emitted", text.StdOut);
        Assert.Empty(_root.GetFiles("*.cs", SearchOption.AllDirectories));
        var changed = Strict(Clean.Replace("return x", "return 0"), 1);
        Assert.NotEqual(file.GetProperty("input").GetProperty("sha256").GetString(),
            changed.GetProperty("files")[0].GetProperty("evidence").GetProperty("input").GetProperty("sha256").GetString());
    }

    [Fact]
    public void OptionOff_PreservesDefaultReportsAndBuildBytes()
    {
        var file = Write(Clean);
        var output = Path.Combine(_root.FullName, "test.cs");
        (string Text, string Json, string Code) Snapshot()
        {
            var text = Run("verify", file);
            var json = Run("verify", file, "--format", "json");
            var build = Run("--input", file, "--output", output);
            Assert.Equal((0, 0, 0), (text.ExitCode, json.ExitCode, build.ExitCode));
            using var document = JsonDocument.Parse(json.StdOut);
            var data = document.RootElement.GetProperty("data");
            Assert.False(data.TryGetProperty("obligations", out _));
            Assert.DoesNotContain("RefinementEntry", text.StdOut);
            return (text.StdOut, json.StdOut.Replace(data.GetProperty("verifiedAt").GetString()!, "TIME"),
                Convert.ToHexString(File.ReadAllBytes(output)));
        }
        var before = Snapshot();
        Strict(Clean, 0);
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("module Empty")]
    [InlineData("module Test\n  func NoSpec public () → int\n    !\n    return 1")]
    [InlineData("module Test\n  func Domain public (int:x | (# > 0)) → int\n    !\n    return x")]
    [InlineData("module Test\n  /// verification-coverage exempt\n  func Only public () → int\n    !\n    => result == 1\n    return 1")]
    public void IncompleteIsNotARefutation(string source)
    {
        Strict(source, 3);
        Assert.Equal(0, Run("verify", Write(source), "--obligations").ExitCode);
    }

    [Fact]
    public void ExemptionOnlyExcusesPresence_FailureOutranksIncomplete()
    {
        var source = Clean + "\n  func Extra public (int:x) → void\n    !\n    return";
        Strict(source, 3);
        var exempt = source.Replace("  func Extra", "  /// verification-coverage exempt\n  func Extra");
        Assert.Equal(1, Strict(exempt, 0).GetProperty("exemptions").GetInt32());
        var failure = exempt.Replace("!\n    return", "!\n    proof (x > 0)");
        Assert.Equal(1, Strict(failure, 1).GetProperty("counts").GetProperty("status").GetProperty("refuted").GetInt32());
        Strict(failure.Replace("  /// verification-coverage exempt\n", ""), 1);
        Assert.Equal(1, Run("verify", Write(failure), "--obligations").ExitCode);
    }

    [Theory]
    [InlineData("10 / # > 0", "refuted", 1)]
    [InlineData("# != 0 && 10 / # > 0", "assumed", 3)]
    [InlineData("# + 1 > 0", "refuted", 1)]
    [InlineData("# < 2147483647 && # + 1 > 0", "proven", 3)]
    public void EntryDefinednessIsNotBooleanSatisfiability(string predicate, string status, int exit)
    {
        var report = Strict(Clean.Replace("# > 0", predicate).Replace("result > 0", "result == x"), exit);
        var owner = report.GetProperty("files")[0].GetProperty("coverage")[0];
        Assert.Equal("proven", owner.GetProperty("consistency").GetProperty("status").GetString());
        Assert.Equal(status, owner.GetProperty("definedness").GetProperty("status").GetString());
    }

    [Fact]
    public void IndividuallySatisfiableButJointlyEmpty_IsVacuous()
    {
        var report = Strict(Clean.Replace("# > 0)", "# > 0), int:y | (x < 0)"), 3);
        var file = report.GetProperty("files")[0];
        Assert.Equal("refuted", file.GetProperty("coverage")[0].GetProperty("consistency").GetProperty("status").GetString());
        Assert.Contains(file.GetProperty("evidence").GetProperty("sites").EnumerateArray(), s => s.GetProperty("isVacuous").GetBoolean());
    }

    [Fact]
    public void AssumptionsAndRefusalsRemainVisible()
    {
        var report = Strict("""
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
                  return m
                func UnannotatedLoop public () → int
                  !
                  => result == 1
                  var int:n = 0
                  while n < 1
                    set n n + 1
                  return n
            """, 3);
        var counts = report.GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("status").GetProperty("proven").GetInt32());
        Assert.Equal(1, counts.GetProperty("assumedByAssumption").GetProperty("reference-model").GetInt32());
        Assert.Single(counts.GetProperty("unsupportedByReason").EnumerateObject());
    }

    [Fact]
    public void BodiesAndSignaturesAreNotLostWhenChannelsOmitThem()
    {
        var report = Strict(Clean + "\n" + """
              interface IReader
                func Read () → int
                  !
              class Box public
                ctor public ()
                  !
                property int:Value public
                  get
                this[int:i] → int
                  get
                    return i
                op + (Box:value, int:other) → int
                  !
                  return other
            """, 3);
        var file = report.GetProperty("files")[0];
        Assert.Equal(["constructor", "function", "indexer", "operator", "property", "signature"],
            file.GetProperty("coverage").EnumerateArray().Select(c => c.GetProperty("role").GetString()).Order());
        Assert.NotEmpty(file.GetProperty("gaps").EnumerateArray());
    }

    [Fact]
    public void BodyBoundaryIsNotEntryEnforcement_AndMissingGuardsBlockPass()
    {
        const string source = Clean + "\n  func Read public (int[]:a, int:i, int:n) → int\n    !\n    return a[i]";
        var options = new CompilationOptions { VerifyContracts = true, ElideProvenGuards = false };
        var result = Program.Compile(source, "test.calr", options);
        var ast = Assert.IsType<ModuleNode>(result.Ast);
        // Indexed types currently exist only in the AST. Use the real generator,
        // not a renamed entry site, to exercise its public body Boundary case.
        var indexed = ast.With(update => update.IndexedTypes = [
            new IndexedTypeNode(TextSpan.Empty, "sized", ast.Functions[1].Parameters[0].TypeName, "int[]", "n", null, new())
        ]);
        var tracker = new ObligationTracker();
        new ObligationGenerator(tracker).Generate(indexed);
        options.ObligationResults = tracker;
        var bounds = Assert.Single(tracker.Obligations, o => o.Kind == ObligationKind.IndexBounds);
        Assert.Equal(ObligationStatus.Boundary, bounds.Status);
        var code = new CSharpEmitter(options.ContractMode, options.VerificationResults, null, tracker)
            { ElideProvenGuards = false, LineDirectiveFilePath = "test.calr" }.Emit(indexed);
        var bytes = System.Text.Encoding.UTF8.GetBytes(source);
        var resultWithIndex = new CompilationResult(new DiagnosticBag(), indexed, code);
        var evidence = ProofObservations.Read(new("test.calr", "test.calr", ProofInventory.Digest(bytes), "", "", ""),
            bytes.Length, source, options, resultWithIndex, new(), code);
        var site = Assert.Single(evidence.Sites, s => s.Kind == "IndexBounds");
        Assert.Equal("runtime-only", site.Status);
        var file = VerifyCommand.ObservedFile.Read(evidence, resultWithIndex, source, options);
        var exempt = file.Coverage.Select(c => c.Name == "Read" ? c with { Presence = "exempt" } : c).ToList();
        int Exit(ProofFile observation) => new VerifyCommand.ObligationReport(
            [file with { Evidence = observation, Coverage = exempt }], true, 1, false).ExitCode;
        Assert.Empty(file.Gaps);
        Assert.Empty(evidence.ObservationErrors);
        Assert.Equal(3, Exit(evidence));
        file.Tracker[site.Id] = new("Discharged", "body-safety");
        var control = evidence with { Sites = evidence.Sites.Select(s => s == site ? s with { Status = "proven" } : s).ToArray() };
        Assert.Equal(0, Exit(control));
        Assert.Equal(3, Exit(control with { ObservationErrors = ["guard not observable"] }));
    }

    [Fact]
    public void ExemptOverrideStillNeedsInheritedPostconditionEvidence()
    {
        var report = Strict("""
            module Test
              class Base public
                func Value public virtual () → int
                  !
                  => result == 1
                  return 1
              class Derived public
                extends Base
                /// verification-coverage exempt
                func Value public override () → int
                  !
                  return 0
            """, 3);
        Assert.Equal(1, report.GetProperty("exemptions").GetInt32());
        Assert.Contains(report.GetProperty("files")[0].GetProperty("gaps").EnumerateArray(),
            g => g.GetString()!.Contains("inherited contract", StringComparison.Ordinal));
    }

    [Fact]
    public void ReportDecodesBomAndHashesOriginalBytes()
    {
        foreach (var encoding in new[] { System.Text.Encoding.Unicode, System.Text.Encoding.UTF32 })
        {
            var file = Write(Clean);
            File.WriteAllText(file, Clean, encoding);
            var run = Run("verify", file, "--obligations", "--strict", "--format", "json");
            Assert.True(run.ExitCode == 0, run.StdOut + run.StdErr);
            using var json = JsonDocument.Parse(run.StdOut);
            var input = json.RootElement.GetProperty("data").GetProperty("obligations")
                .GetProperty("files")[0].GetProperty("evidence").GetProperty("input");
            Assert.Equal(ProofInventory.Digest(File.ReadAllBytes(file)), input.GetProperty("sha256").GetString());
        }
    }

    [Fact]
    public void FieldShadowsModuleTargetOnlyInItsOwnScope()
    {
        const string source = Clean + "\n" + """
              func f private (int:x) → int
                return x
              func Other private (int:f) → int
                return f
              func Direct private () → int
                return f(0)
              class OtherOwner public
                func f public (int:x | (# > 0)) → int
                  !
                  return x
            """;
        Strict(source, 0);
        var report = Strict(source + "\n" + """
              class Box public
                field Func<int,int>:f private ! = Identity
                func Invoke private () → int
                  return f(0)
            """, 3);
        var gap = Assert.Single(report.GetProperty("files")[0].GetProperty("gaps").EnumerateArray());
        Assert.Contains("unresolved target f", gap.GetString());
    }

    [Fact]
    public void MutableRebindNeedsEvidenceForEstablishedParameterGuard()
    {
        var report = Strict(Clean + "\n  func Reset public (int:x | (# > 0)) → void\n    !\n    var x = 0", 3);
        Assert.Contains(report.GetProperty("files")[0].GetProperty("gaps").EnumerateArray(),
            g => g.GetString()!.Contains("guarded rebind of x", StringComparison.Ordinal));
    }

    [Fact]
    public void RawStatementCannotHideCall()
    {
        var report = Strict(Clean + "\n  func Invoke private () → void\n    raw member:post-validation-fallback:Other:opaque%20body 12\nIdentity(0);", 3);
        Assert.Contains(report.GetProperty("files")[0].GetProperty("gaps").EnumerateArray(),
            g => g.GetString()!.Contains("RawCSharpNode", StringComparison.Ordinal));
    }

    [Fact]
    public void AliasCallCannotHideRefinedTarget()
    {
        var report = Strict(Clean + "\n" + """
              func Invoke private () → int
                let Func<int,int>:f = Identity
                return f(0)
            """, 3);
        Assert.Contains(report.GetProperty("files")[0].GetProperty("gaps").EnumerateArray(),
            g => g.GetString()!.Contains("unresolved target f", StringComparison.Ordinal));
    }

    [Fact]
    public void UnverifiedModuleInvariantBlocksCleanProof()
    {
        var report = Strict(Clean + "\n  invariant false", 3);
        Assert.Contains(report.GetProperty("files")[0].GetProperty("gaps").EnumerateArray(),
            g => g.GetString()!.Contains("module invariant", StringComparison.Ordinal));
    }

    [Fact]
    public void ExactMemberCallSatisfiesStrictCoverageWithoutChangingSubtype()
    {
        var report = Strict(Clean + "\n" + """
              class Box public
                func Positive private (int:v | (# > 0)) → int
                  return v
                func Invoke private () → int
                  return this.Positive(1)
            """, 0);
        var site = Assert.Single(report.GetProperty("files")[0].GetProperty("evidence").GetProperty("sites").EnumerateArray(),
            s => s.GetProperty("kind").GetString() == "Subtype");
        Assert.Equal("proven", site.GetProperty("status").GetString());
        Assert.Equal("none", site.GetProperty("guard").GetString());
    }

    [Fact]
    public void FailedMemberCallOverridesCleanProof()
    {
        var report = Strict(Clean + "\n" + """
              class Box public
                func Invoke private () → int
                  return Identity(0)
            """, 1);
        Assert.Contains(report.GetProperty("files")[0].GetProperty("evidence").GetProperty("sites").EnumerateArray(),
            s => s.GetProperty("kind").GetString() == "Subtype" && s.GetProperty("status").GetString() == "refuted");
    }

    [Fact]
    public void CallSiteFailureAndMissingInputOverrideIncompleteness()
    {
        var report = Strict(Clean + "\n  func Caller public () → int\n    !\n    return Identity(0)", 1);
        Assert.Contains(report.GetProperty("files")[0].GetProperty("evidence").GetProperty("sites").EnumerateArray(),
            s => s.GetProperty("kind").GetString() == "Subtype" && s.GetProperty("status").GetString() == "refuted");
        var file = Write("module Empty");
        Assert.Equal(1, Run("verify", file, "missing.calr", "--obligations", "--strict").ExitCode);
        var missingOption = Run("verify", file, "--strict", "--weakening-check", "X");
        Assert.Equal(2, missingOption.ExitCode);
        Assert.Equal("--strict requires --obligations.", missingOption.StdErr.Trim());
        var conflict = Run("verify", file, "--obligations", "--strict", "--weakening-check", "X");
        Assert.Equal(2, conflict.ExitCode);
        Assert.Equal("--obligations cannot be combined with --weakening-check.", conflict.StdErr.Trim());
        Assert.Equal(2, Run("verify", file, "--strict").ExitCode);
        Assert.Equal(2, Run("verify", file, "--obligations", "--weakening-check", "X").ExitCode);
    }
}
