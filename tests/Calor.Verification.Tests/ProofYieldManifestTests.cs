using System.Text;
using System.Text.Json;
using Calor.Compiler;
using Calor.Compiler.Reporting;
using Xunit;
using Inventory = Calor.Compiler.Reporting.ProofInventory;

namespace Calor.Verification.Tests;

public sealed class ProofYieldManifestTests
{
    private static string DataDirectory
    {
        get
        {
            for (DirectoryInfo? directory = new(AppContext.BaseDirectory);
                 directory != null; directory = directory.Parent)
            {
                var path = Path.Combine(directory.FullName, "bench", "proof-yield");
                if (File.Exists(Path.Combine(path, "manifest.json")))
                    return path;
            }
            throw new DirectoryNotFoundException("Cannot locate the frozen proof-yield manifest.");
        }
    }

    private sealed record Manifest(int SchemaVersion, ProofInput[] Files);

    private static Manifest ReadManifest() =>
        JsonSerializer.Deserialize<Manifest>(
            File.ReadAllText(Path.Combine(DataDirectory, "manifest.json")), JsonSerializerOptions.Web)
        ?? throw new InvalidDataException("Missing proof-yield manifest.");

    [Fact]
    public void EveryFrozenModuleHasBothLayersAndDefaultCompiles()
    {
        var manifest = ReadManifest();
        Assert.NotEmpty(manifest.Files);
        Assert.Equal(["corpus", "kernel"],
            manifest.Files.Select(f => f.Stratum).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(manifest.Files.Length, manifest.Files
            .DistinctBy(f => (f.Stratum, f.Layer, f.Project, f.LogicalPath)).Count());
        foreach (var module in manifest.Files.GroupBy(f => (f.Stratum, f.Project, f.LogicalPath)))
        {
            string[] expected = module.Key.Stratum == "corpus" ? ["agent", "hand"] : ["as-authored", "hand"];
            Assert.Equal(expected, module.Select(f => f.Layer).Order(StringComparer.Ordinal));
        }
        foreach (var input in manifest.Files)
        {
            var path = Path.GetFullPath(input.Path, DataDirectory);
            Assert.StartsWith(DataDirectory + Path.DirectorySeparatorChar, path, StringComparison.Ordinal);
            Assert.EndsWith(".calr.txt", path, StringComparison.Ordinal);
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(input.Sha256, Inventory.Digest(bytes));
            var result = Program.Compile(Encoding.UTF8.GetString(bytes), input.LogicalPath,
                new CompilationOptions());
            Assert.False(result.HasErrors,
                $"{input.Stratum}/{input.Layer}/{input.LogicalPath}: " +
                string.Join(Environment.NewLine, result.Diagnostics.Errors));
            Assert.NotEmpty(result.GeneratedCode);
        }
    }

    [Fact]
    public void BeforeCountsUseCompleteObservationsAndLiteralSourceClauses()
    {
        using var baseline = JsonDocument.Parse(File.ReadAllText(Path.Combine(DataDirectory, "before.json")));
        var manifest = ReadManifest();
        Assert.Equal(Inventory.Digest(File.ReadAllBytes(Path.Combine(DataDirectory, "manifest.json"))),
            baseline.RootElement.GetProperty("manifestSha256").GetString());
        foreach (var stratum in baseline.RootElement.GetProperty("strata").EnumerateObject())
        {
            var saved = stratum.Value.GetProperty("inventory");
            var report = saved.Deserialize<Inventory>(JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Missing before inventory.");
            Assert.True(report.Complete);
            Assert.Equal(0, report.MissingSourceCensuses);
            Assert.Equal(report.Counts.Total, report.Counts.Status.Values.Sum());
            Assert.Equal(report.Counts.Total,
                report.Files.SelectMany(f => f.Sites).Count(s => s.Kind != "RefinementSatisfiability"));
            Assert.True(JsonElement.DeepEquals(saved.GetProperty("counts"),
                JsonSerializer.SerializeToElement(report.Counts, JsonSerializerOptions.Web)));
            Assert.All(report.Files, file =>
            {
                Assert.True(file.Verified && file.ContractsReached && file.ObligationsReached);
                Assert.Empty(file.ObservationErrors);
                Assert.NotNull(file.Declarations);
                Assert.Contains(manifest.Files, input => input == file.Input);
            });
            foreach (var layer in report.Files.GroupBy(f => f.Input.Layer))
            {
                var source = stratum.Value.GetProperty("sourceClausesByLayer").GetProperty(layer.Key);
                var literal = layer.SelectMany(f => f.Declarations!).Sum(d => d.Postconditions + d.Refinements);
                Assert.Equal(literal, source.GetProperty("literalSourceContractClauses").GetInt32());
                var sourceFiles = layer.Select(f => f with
                {
                    Sites = f.Sites.Where(s =>
                        s.Kind is "Postcondition" or "RefinementEntry" or "RefinementReturn").ToArray()
                }).ToArray();
                var counts = Inventory.Count(sourceFiles);
                Assert.Equal(literal, counts.Total);
                Assert.True(JsonElement.DeepEquals(source.GetProperty("allContractCounts"),
                    JsonSerializer.SerializeToElement(counts, JsonSerializerOptions.Web)));
                var behavioral = Inventory.Count(layer.Select(f => f with
                {
                    Sites = f.Sites.Where(s => s.Kind == "Postcondition").ToArray()
                }).ToArray());
                Assert.True(JsonElement.DeepEquals(source.GetProperty("behavioralContractCounts"),
                    JsonSerializer.SerializeToElement(behavioral, JsonSerializerOptions.Web)));
                Assert.All(sourceFiles.SelectMany(f => f.Sites).Where(s => s.Status == "proven"), site =>
                {
                    Assert.False(site.IsVacuous);
                    Assert.Empty(site.Assumptions);
                });
            }
        }
    }

    [Fact]
    public void BodyBaselineCorrelatesEveryWrittenPostconditionToItsCallable()
    {
        using var document = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(DataDirectory, "body-coverage-before.json")));
        var root = document.RootElement;
        var scopes = root.GetProperty("corpus").EnumerateObject().Select(p => p.Value)
            .Append(root.GetProperty("samples"));
        foreach (var scope in scopes)
        {
            Assert.True(scope.GetProperty("complete").GetBoolean());
            Assert.Equal(0, scope.GetProperty("missingSourceCensuses").GetInt32());
            var bodies = scope.GetProperty("postconditionBearingBodies").EnumerateArray().ToArray();
            var written = 0;
            foreach (var file in scope.GetProperty("files").EnumerateArray())
            {
                Assert.True(file.GetProperty("verified").GetBoolean());
                Assert.True(file.GetProperty("contractsReached").GetBoolean());
                Assert.True(file.GetProperty("obligationsReached").GetBoolean());
                Assert.Empty(file.GetProperty("observationErrors").EnumerateArray());
                foreach (var declaration in file.GetProperty("declarations").EnumerateArray()
                    .Where(d => d.GetProperty("postconditions").GetInt32() > 0))
                {
                    written++;
                    var body = Assert.Single(bodies, b =>
                        b.GetProperty("logicalPath").GetString() ==
                            file.GetProperty("input").GetProperty("logicalPath").GetString() &&
                        b.GetProperty("declaration").GetProperty("id").GetString() ==
                            declaration.GetProperty("id").GetString());
                    Assert.Equal(declaration.GetProperty("postconditions").GetInt32(),
                        body.GetProperty("postconditionSites").GetArrayLength());
                    Assert.All(body.GetProperty("postconditionSites").EnumerateArray(), site =>
                        Assert.Equal(declaration.GetProperty("id").GetString(),
                            site.GetProperty("functionId").GetString()));
                }
            }
            Assert.Equal(written, bodies.Length);
        }
    }
}
