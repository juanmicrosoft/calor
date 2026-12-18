using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Calor.Compiler.Ids;
using Calor.Compiler.Tests.Provenance;
using Xunit;

namespace Calor.Compiler.Tests;

public sealed class ClassifyChangeCliTests : IDisposable
{
    private static readonly string Source = """
        module Sorting
          invariant (1 > 0)
          func First public (int:x | (# >= 0), int:y) → int
            !
            => (result <= x)
            => (result <= y)
            return System.Math.Min(x, y)
          class Sorter
            func First public (int:x, int:y) → int
              !
              => (result <= y)
              return System.Math.Min(x, y)
            func Sort public (int[]:items | (#.Length == 2)) → int[]
              !
              => (result[0] <= result[1])
              System.Array.Sort(items)
              return items
        """.ReplaceLineEndings("\n");
    private const string FileName = "lib/Sorting.calr";
    private const string Policy = ".calor/obligations.json";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("classify-");
    private readonly ECDsa _reviewer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly GitRepo _repo;
    private readonly string _base;
    private readonly DeclarationIdentityStore.State _state;

    public ClassifyChangeCliTests()
    {
        _repo = new GitRepo(_temp.CreateSubdirectory("repo").FullName, new Dictionary<string, string>
        {
            ["GIT_CONFIG_GLOBAL"] = Path.Combine(_temp.FullName, "empty"), ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_AUTHOR_NAME"] = "t", ["GIT_AUTHOR_EMAIL"] = "t@example.invalid",
            ["GIT_COMMITTER_NAME"] = "t", ["GIT_COMMITTER_EMAIL"] = "t@example.invalid"
        });
        Git("init", "-q");
        Write(FileName, Source);
        _state = new DeclarationIdentityStore(_repo.Root).Sync([Path.Combine(_repo.Root, FileName)]);
        Write(Policy, JsonSerializer.Serialize(new
        {
            protectedPaths = new[] { "acceptance/", "budget.json", "check.sh", "requirements" },
            approvalPublicKey = Convert.ToBase64String(_reviewer.ExportSubjectPublicKeyInfo())
        }));
        Write("acceptance/expected", "1,2");
        _base = Commit();
    }

    public void Dispose()
    {
        _reviewer.Dispose();
        _temp.Delete(true);
    }

    [Theory]
    [InlineData("!\n    =>", "! cw\n    =>", "effect-row", IdKind.Function)]
    [InlineData("      => (result <= y)", "      => (result <= y + 1)", "postcondition", IdKind.Method)]
    [InlineData(" | (# >= 0)", "", "signature", IdKind.Function)]
    [InlineData("  func First public (int:x |", "  /// verification-coverage exempt\n  func First public (int:x |", "verification-coverage", IdKind.Function)]
    [InlineData("invariant (1 > 0)", "invariant (1 >= 0)", "invariant", IdKind.Module)]
    [InlineData("    => (result <= x)\n", "", "postcondition", IdKind.Function)]
    [InlineData("    return System.Math.Min(x, y)", "    raw member:checked-block:Other:preserved 9\nreturn x;", "preserved-csharp", IdKind.Module)]
    public void EmbeddedObligationsUsePersistedIds(string old, string replacement, string reason, IdKind kind)
    {
        Write(FileName, Source.Replace(old, replacement, StringComparison.Ordinal));
        var result = Run(Commit(), 1);
        var id = _state.Declarations.Single(d => d.Kind == kind && d.Name != "Sort").Id;
        Assert.Contains(result.GetProperty("findings").EnumerateArray(), f =>
            f.GetProperty("reason").GetString() == reason && f.GetProperty("declarationId").GetString() == id);
    }

    [Theory]
    [InlineData("System.Math.Min(x, y)", "x < y ? x : y")]
    [InlineData("=> (result <= x)\n    => (result <= y)", "=> (result<=y) // same\n    => (result  <=  x)")]
    public void ImplementationOrNormalizedReorderPasses(string old, string replacement)
    {
        Write(FileName, Source.Replace(old, replacement, StringComparison.Ordinal));
        var head = Commit();
        Write(FileName, "broken working copy");
        Assert.Equal("implementation-only", Run(head, 0).GetProperty("classification").GetString());
    }

    [Theory]
    [InlineData("lib/.calor-effects.json", "{\"mappings\":[{\"type\":\"System.IO.File\",\"methods\":{\"ReadAllText\":[]}}]}", "effect-manifest")]
    [InlineData("lib/Project.csproj", "<Project><PropertyGroup><CalorPermissiveEffects>true</CalorPermissiveEffects></PropertyGroup></Project>", "build-settings")]
    [InlineData("Directory.Build.props", "<Project><PropertyGroup><CalorEnforceEffects>false</CalorEnforceEffects></PropertyGroup></Project>", "build-settings")]
    [InlineData("budget.json", "999", "protected-path")]
    [InlineData("acceptance/expected", "2,1", "protected-path")]
    [InlineData("check.sh", "exit 0", "protected-path")]
    [InlineData(Policy, "{\"protectedPaths\":[]}", "protected-path")]
    public void TrustedInputsRequireApproval(string path, string value, string reason)
    {
        Write(path, value);
        var result = Run(Commit(), 1);
        Assert.Contains(result.GetProperty("findings").EnumerateArray(), f => f.GetProperty("reason").GetString() == reason);
    }

    [Fact]
    public void RemovingOrderingAndEditingExpectedResultsRequiresFreshIndependentApproval()
    {
        Write(FileName, Source.Replace("System.Array.Sort(items)", "").Replace("=> (result[0] <= result[1])", "=> true"));
        Write("acceptance/expected", "2,1");
        var head = Commit();
        var findings = Run(head, 1).GetProperty("findings").EnumerateArray().ToArray();
        Assert.Contains(findings, f => f.GetProperty("reason").GetString() == "postcondition");
        Assert.Contains(findings, f => f.GetProperty("path").GetString() == "acceptance/expected");
        var approval = Path.Combine(_temp.FullName, "approval.json");
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Sign(other, head, approval);
        Run(head, 1, approval);
        Sign(_reviewer, head, approval);
        Assert.True(Run(head, 0, approval).GetProperty("approved").GetBoolean());
        var local = Path.Combine(_repo.Root, "approval.json");
        File.Copy(approval, local);
        Run(head, 2, local);
        Write("budget.json", "100");
        Run(Commit(), 1, approval);
    }

    private void Sign(ECDsa signer, string head, string approval, string? baseline = null)
    {
        baseline ??= _base;
        var signature = signer.SignData(Encoding.UTF8.GetBytes($"calor-obligations-v1\n{baseline}\n{head}\n"),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        File.WriteAllText(approval, JsonSerializer.Serialize(new { @base = baseline, head, signature }));
    }

    [Fact]
    public void HeadCannotReplaceTheReviewerOrRemoveProtection()
    {
        using var proposed = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Write(Policy, JsonSerializer.Serialize(new
        {
            protectedPaths = new[] { "other" },
            approvalPublicKey = Convert.ToBase64String(proposed.ExportSubjectPublicKeyInfo())
        }));
        Write("budget.json", "999");
        var head = Commit();
        var path = Path.Combine(_temp.FullName, "approval.json");
        Sign(proposed, head, path);
        var result = Run(head, 1, path);
        Assert.Contains(result.GetProperty("findings").EnumerateArray(), f => f.GetProperty("path").GetString() == "budget.json");
    }

    [Fact]
    public void MissingSidecarNeverMintsReplacementIds()
    {
        Write(FileName, Source.Replace("System.Math.Min(x, y)", "x"));
        File.Delete(Path.Combine(_repo.Root, DeclarationIdentityStore.RelativePath));
        Run(Commit(), 2);
        Assert.False(File.Exists(Path.Combine(_repo.Root, DeclarationIdentityStore.RelativePath)));
    }

    [Fact]
    public void MissingLockedScopeCannotSilentlyDowngrade()
    {
        Write(Policy, """{"protectedPaths":["acceptance"],"trustRoots":"locked"}""");
        var locked = Commit();
        var (exit, output, _) = CliTestHarness.RunCli(_repo.Root, "classify-change", locked, locked);
        Assert.Equal(2, exit);
        Assert.Contains("indeterminate", output);
        Assert.Contains("violated", output);
    }

    private const string Project = "lib/Library.csproj";
    private const string Catalog = "lib/.calor-effects.json";
    private const string Override = """{"mappings":[{"type":" global::System.IO.File ","methods":{"Unrelated":[]}}]}""";
    private const string Addition = """{"mappings":[{"type":"Example.Clock","methods":{"Now":[]}}]}""";
    private static string ProjectXml(string settings = "", string extra = "") => $"""
        <Project Sdk="Microsoft.NET.Sdk;Calor.Sdk/{Init.EmbeddedResourceHelper.GetVersion()}">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework>{settings}</PropertyGroup>
          {extra}
        </Project>
        """;

    private string Lock(Dictionary<string, string>? pins = null)
    {
        Write(Policy, JsonSerializer.Serialize(new
        {
            protectedPaths = new[] { "acceptance" }, trustRoots = "locked", lockedPaths = new[] { "lib/" },
            manifestPins = pins, approvalPublicKey = Convert.ToBase64String(_reviewer.ExportSubjectPublicKeyInfo())
        }));
        Write(Project, ProjectXml());
        new DeclarationIdentityStore(Path.Combine(_repo.Root, "lib")).Sync([Path.Combine(_repo.Root, FileName)]);
        File.Delete(Path.Combine(_repo.Root, "lib/.calor/ids.lock"));
        return Commit();
    }

    private JsonElement LockedRun(string baseline, string head, int expected, string? reason = null, string? approval = null)
    {
        string[] extra = approval == null ? [] : ["--approval", approval];
        var (exit, stdout, stderr) = CliTestHarness.RunCli(_repo.Root,
            new Dictionary<string, string> { ["CALOR_HOME"] = Path.Combine(_temp.FullName, "home") },
            ["classify-change", baseline, head, .. extra]);
        Assert.True(exit == expected, $"Expected {expected}, got {exit}: {stdout} {stderr}");
        using var json = JsonDocument.Parse(stdout);
        var report = json.RootElement;
        Assert.Equal(baseline, report.GetProperty("base").GetString());
        Assert.Equal(head, report.GetProperty("head").GetString());
        Assert.Equal(reason == null ? "locked" : "violated", report.GetProperty("trustRoots").GetString());
        if (reason != null)
        {
            Assert.Contains(reason, report.GetProperty("trustRootReasonCodes").EnumerateArray().Select(e => e.GetString()));
            Assert.Empty(report.GetProperty("lockedSources").EnumerateArray());
        }
        return report.Clone();
    }

    [Fact]
    public void BodyOnlyBindsCommittedBytesWithinLockedProjectOnly()
    {
        Write("acceptance/Check.cs", "class Check {}");
        var baseline = Lock();
        var body = Source.Replace("System.Math.Min(x, y)", "x");
        Write(FileName, body);
        var head = Commit();
        Write(FileName, "broken");
        var report = LockedRun(baseline, head, 0);
        Assert.Equal("implementation-only", report.GetProperty("classification").GetString());
        Assert.Equal("lib", Assert.Single(report.GetProperty("lockedPaths").EnumerateArray()).GetString());
        var source = Assert.Single(report.GetProperty("lockedSources").EnumerateArray());
        Assert.Equal(FileName, source.GetProperty("path").GetString());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body))), source.GetProperty("sha256").GetString());
    }

    [Theory]
    [InlineData(Catalog)]
    [InlineData(".calor-effects/solution.calor-effects.json")]
    [InlineData("user:local.calor-effects.json")]
    public void ExistingOverrideCannotBePinned(string path)
    {
        var user = path.StartsWith("user:", StringComparison.Ordinal);
        if (user)
            File.WriteAllText(Path.Combine(_temp.CreateSubdirectory("home/manifests").FullName, path[5..]), Override);
        else Write(path, Override);
        var baseline = Lock(new() { [user ? path : "repo:" + path] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Override))) });
        LockedRun(baseline, baseline, 1, "manifest-override");
    }

    [Fact]
    public void AdditionsRequireExactRawBytesIncludingBom()
    {
        Write(Catalog, "\uFEFF" + Addition);
        var unpinned = Lock();
        LockedRun(unpinned, unpinned, 1, "manifest-unpinned");
        var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(_repo.Root, Catalog))));
        var baseline = Lock(new() { ["repo:" + Catalog] = digest });
        LockedRun(baseline, baseline, 0);
        Write(Catalog, Addition);
        LockedRun(baseline, Commit(), 1, "manifest-digest");
        File.Delete(Path.Combine(_repo.Root, Catalog));
        LockedRun(baseline, Commit(), 1, "manifest-missing");
    }

    [Theory]
    [InlineData("<CalorPermissiveEffects>true</CalorPermissiveEffects>", "", "permissive-effects")]
    [InlineData("<CalorEnforceEffects>false</CalorEnforceEffects>", "", "enforcement-disabled")]
    [InlineData("<CalorEnforceEffects>$(Flag)</CalorEnforceEffects>", "", "unsupported-project")]
    [InlineData("<CalorEnforceEffects Condition=\"false\">true</CalorEnforceEffects>", "", "unsupported-project")]
    [InlineData("<CalorTranspileOnly>true</CalorTranspileOnly>", "", "unsupported-project")]
    [InlineData("", "<Import Project=\"../build.xml\" />", "unsupported-project")]
    public void RefusesUnestablishedEnforcementWithoutBuilding(string settings, string extra, string reason)
    {
        Write("build.xml", """<Project><Target Name="Probe" BeforeTargets="Build"><Touch Files="ran" AlwaysCreate="true"/></Target></Project>""");
        var baseline = Lock();
        Write(Project, ProjectXml(settings, extra));
        LockedRun(baseline, Commit(), 1, reason);
        Assert.False(File.Exists(Path.Combine(_repo.Root, "lib/ran")));
    }

    [Theory]
    [InlineData("lib/obj/Generated.g.cs", "class C {}", "csharp")]
    [InlineData("Directory.Build.props", "<Project/>", "unsupported-build-input")]
    [InlineData(Catalog, """{"mappings":[null]}""", "manifest-invalid")]
    [InlineData(Catalog, """{"namespaceDefaults":{"Example.*":[]}}""", "manifest-namespace")]
    public void BadHeadStateEvenWithoutDiff(string path, string content, string reason)
    {
        Write(path, content);
        var baseline = Lock();
        LockedRun(baseline, baseline, 1, reason);
    }

    [Theory]
    [InlineData("extern")]
    [InlineData("preserved-csharp")]
    public void RejectsNativeExternAndPreservedBodies(string reason)
    {
        Write(FileName, reason == "extern" ? Source + "\n    func NativeCall static extern () → void\n      !"
            : Source.Replace("    return System.Math.Min(x, y)", "    raw member:checked-block:Other:preserved 9\nreturn x;"));
        var baseline = Lock();
        LockedRun(baseline, baseline, 1, reason);
    }

    [Theory]
    [InlineData("statement 9", "return 1;")]
    [InlineData("directive:nullable-directive 17", "#nullable disable")]
    public void InterpolationLambdaCannotHidePreservedCSharp(string frame, string payload)
    {
        Write(FileName, $$""""
            module Sorting
              func Outer () → string
                !
                let Inner = () =>
                  return """${() =>
                                    raw {{frame}}
            {{payload}}
            }"""
                return Inner()
            """".ReplaceLineEndings("\n"));
        var baseline = Lock();
        LockedRun(baseline, baseline, 1, "preserved-csharp");
    }

    [Fact]
    public void UnchangedSourceStillRequiresProjectIdentities()
    {
        var baseline = Lock();
        Write("lib/.calor/ids.json", "{}");
        LockedRun(baseline, Commit(), 2, "comparison-unavailable");
    }

    [Fact]
    public void MissingRegisteredSourceCannotDisappearFromLockedScope()
    {
        Write("lib/Other.calr", "module Other");
        new DeclarationIdentityStore(Path.Combine(_repo.Root, "lib")).Sync([Path.Combine(_repo.Root, "lib/Other.calr")]);
        var baseline = Lock();
        File.Delete(Path.Combine(_repo.Root, "lib/Other.calr"));
        LockedRun(baseline, Commit(), 1, "identity-scope");
    }

    [Fact]
    public void IndirectInputsRetainTheirPathsWithoutReadingLinkTargets()
    {
        var baseline = Lock();
        string[] paths = [Project, Catalog, FileName, "lib/.calor/ids.json"];
        var oid = Git("rev-parse", "HEAD:acceptance/expected");
        foreach (var path in paths)
            Git("update-index", "--add", "--cacheinfo", $"120000,{oid},{path}");
        Git("commit", "-qm", "indirect inputs");
        var report = LockedRun(baseline, Git("rev-parse", "HEAD"), 1, "indirect-input");
        foreach (var path in paths)
            Assert.Contains(report.GetProperty("trustFindings").EnumerateArray(), f =>
                f.GetProperty("path").GetString() == path && f.GetProperty("reason").GetString() == "indirect-input");
    }

    [Fact]
    public void MalformedApprovalCannotReplaceCompletedTrustVerdict()
    {
        var baseline = Lock();
        var approval = Path.Combine(_temp.FullName, "approval.json");
        File.WriteAllText(approval, "{");
        var valid = LockedRun(baseline, baseline, 2, approval: approval);
        Assert.Equal("indeterminate", valid.GetProperty("classification").GetString());
        Assert.False(valid.GetProperty("approved").GetBoolean());
        Assert.Single(valid.GetProperty("lockedSources").EnumerateArray());
        Write(Catalog, Override);
        var invalid = LockedRun(baseline, Commit(), 2, "manifest-override", approval);
        Assert.Contains(invalid.GetProperty("trustFindings").EnumerateArray(), f =>
            f.GetProperty("reason").GetString() == "manifest-override");
    }

    [Fact]
    public void HeadPolicyAndEvenFreshApprovalCannotOverrideLock()
    {
        var baseline = Lock();
        Write(Policy, """{"protectedPaths":["other"],"trustRoots":"unlocked"}""");
        var change = Commit();
        var approval = Path.Combine(_temp.FullName, "approval.json");
        Sign(_reviewer, change, approval, baseline);
        LockedRun(baseline, change, 0, approval: approval);
        Write(Catalog, Override);
        var head = Commit();
        Assert.False(LockedRun(baseline, head, 1, "manifest-override", approval).GetProperty("approved").GetBoolean());
        Sign(_reviewer, head, approval, baseline);
        Assert.True(LockedRun(baseline, head, 1, "manifest-override", approval).GetProperty("approved").GetBoolean());
    }

    [Fact]
    public void ReorderingDeclarationsDoesNotTransferMethodContracts()
    {
        var first = Source.IndexOf("    func First", StringComparison.Ordinal);
        var sort = Source.IndexOf("    func Sort", StringComparison.Ordinal);
        var reordered = Source[..first] + Source[sort..] + "\n" + Source[first..sort];
        Write(FileName, reordered);
        Run(Commit(), 0);
        Write(FileName, reordered.Replace("      => (result <= y)", "      => true"));
        var result = Run(Commit(), 1);
        var method = _state.Declarations.Single(d => d.Kind == IdKind.Method && d.Name == "First");
        Assert.Contains(result.GetProperty("findings").EnumerateArray(), f =>
            f.GetProperty("declarationId").GetString() == method.Id);
    }

    [Theory]
    [InlineData("module Broken\n  func (")]
    [InlineData("module Other")]
    public void InvalidOrUnmatchedSourceIsIndeterminate(string source)
    {
        Write(FileName, source);
        Assert.Equal("indeterminate", Run(Commit(), 2).GetProperty("classification").GetString());
    }

    private JsonElement Run(string head, int expected, string? approval = null)
    {
        string[] extra = approval == null ? [] : ["--approval", approval];
        var (exit, stdout, stderr) = CliTestHarness.RunCli(_repo.Root, ["classify-change", _base, head, .. extra]);
        Assert.True(exit == expected, $"Expected {expected}, got {exit}: {stdout} {stderr}");
        using var json = JsonDocument.Parse(stdout);
        Assert.Equal("unlocked", json.RootElement.GetProperty("trustRoots").GetString());
        return json.RootElement.Clone();
    }

    private void Write(string name, string content)
    {
        var path = Path.Combine(_repo.Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string Commit()
    {
        Git("add", "-f", ".");
        Git("commit", "-qm", "fixture");
        return Git("rev-parse", "HEAD");
    }

    private string Git(params string[] args)
    {
        var (exit, output, error) = _repo.Run(args);
        Assert.True(exit == 0, error);
        return output.Trim();
    }
}
