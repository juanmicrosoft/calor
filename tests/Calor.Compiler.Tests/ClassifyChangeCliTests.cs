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

    private void Sign(ECDsa signer, string head, string approval)
    {
        var signature = signer.SignData(Encoding.UTF8.GetBytes($"calor-obligations-v1\n{_base}\n{head}\n"),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        File.WriteAllText(approval, JsonSerializer.Serialize(new { @base = _base, head, signature }));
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
    public void UnsupportedLockedPolicyCannotSilentlyDowngrade()
    {
        Write(Policy, """{"protectedPaths":["acceptance"],"trustRoots":"locked"}""");
        var locked = Commit();
        var (exit, output, _) = CliTestHarness.RunCli(_repo.Root, "classify-change", locked, locked);
        Assert.Equal(2, exit);
        Assert.Contains("indeterminate", output);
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
