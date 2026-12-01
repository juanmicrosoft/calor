using System.Text.Json;
using Calor.Compiler.Migration;
using Calor.Compiler.Parsing;
using Calor.Compiler.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Conversion.Tests;

public class CSharp15ConversionTests
{
    private sealed record Fixture(string Source, string[] Kinds, string Boundary, string Preserved,
        string[] Net10Errors, bool PreviewMemorySafety = false);
    private sealed record Catalog(string[] AddedKinds, Dictionary<string, Fixture> Fixtures);

    private static readonly string Root = Path.Combine(ActiveSyntaxInputs.RepositoryRoot, "tests", "TestData", "CSharp15");
    private static readonly Catalog Cases = JsonSerializer.Deserialize<Catalog>(
        File.ReadAllText(Path.Combine(Root, "fixtures.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    private static readonly Lazy<MetadataReference[]> Net10References = new(() =>
    {
        var runtime = new DirectoryInfo(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        var packs = Path.Combine(runtime.Parent!.Parent!.Parent!.FullName, "packs", "Microsoft.NETCore.App.Ref");
        var refs = Directory.EnumerateDirectories(packs).OrderDescending(StringComparer.Ordinal)
            .Select(pack => Path.Combine(pack, "ref", "net10.0")).First(Directory.Exists);
        return Directory.GetFiles(refs, "*.dll").Select(path => MetadataReference.CreateFromFile(path)).ToArray();
    });

    public static IEnumerable<object[]> Examples => Cases.Fixtures.Keys.Select(name => new object[] { name });

    [Fact]
    public void NumericVersionAndEveryNewKindAreAccountedFor()
    {
        Assert.True(LanguageVersionFacts.TryParse("15", out var version));
        Assert.Equal(LanguageVersion.CSharp15, version);
        var old = File.ReadAllLines(Path.Combine(Root, "syntax-kinds-5.3.0.txt"));
        var current = Enum.GetNames<SyntaxKind>();
        Assert.Empty(old.Except(current));
        Assert.Equal(Cases.AddedKinds, current.Except(old).Order(StringComparer.Ordinal));
        Assert.Empty(Cases.AddedKinds.Except(Cases.Fixtures.Values.SelectMany(f => f.Kinds)));
    }

    [Theory]
    [MemberData(nameof(Examples))]
    public void ParseAndPreserveWithoutChangingThePayload(string name)
    {
        var fixture = Cases.Fixtures[name];
        var options = fixture.PreviewMemorySafety
            ? new CSharpParseOptions(LanguageVersion.Preview).WithFeatures(
                new Dictionary<string, string> { ["updated-memory-safety-rules"] = "true" })
            : new CSharpParseOptions(LanguageVersion.CSharp15);
        var tree = CSharpSyntaxTree.ParseText(fixture.Source, options);
        Assert.Empty(tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var root = tree.GetRoot();
        var kinds = root.DescendantNodesAndTokens().Select(n => n.Kind().ToString()).ToHashSet();
        Assert.Empty(fixture.Kinds.Except(kinds));
        var boundary = root.DescendantNodesAndSelf().First(n => n.Kind().ToString() == fixture.Boundary);

        var converter = new CSharpToCalorConverter(new ConversionOptions
        {
            ParseOptions = options,
            // These declarations need .NET 11 runtime metadata. Test their syntax and
            // conversion without misrepresenting an emit against .NET 10 as successful.
            ValidateRoundTripCSharp = fixture.Net10Errors.Length == 0
        });
        var result = converter.Convert(fixture.Source, name + ".cs");
        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.Equal(0, result.DropCount);
        var loss = Assert.Single(result.Losses);
        Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
        Assert.Equal(fixture.Preserved, loss.Feature);
        Assert.True(FeatureSupport.IsKnownPreservationReason(loss.Feature));
        Assert.Equal(SupportLevel.NotSupported, FeatureSupport.GetFeatureInfo(loss.Feature)?.Support);
        var frame = Assert.Single(RawCSharpFrame.ReadTokens(result.CalorSource!).Select(t => t.Value).OfType<RawCSharpFrame>());
        Assert.Equal(fixture.Preserved, frame.FeatureName);
        Assert.Equal(boundary.ToFullString(), frame.Code);

        using var buffer = new MemoryStream();
        var errors = CSharpCompilation.Create("CSharp15Fixture", [tree], Net10References.Value,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true))
            .Emit(buffer).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(fixture.Net10Errors, errors.Select(d => d.Id).Distinct().Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConditionalUnionPreservesBothAlternativesExactlyOnce(bool firstBranchActive)
    {
        const string left = "public union First(int, string);\n";
        const string right = "public union Second(bool, long);\n";
        var result = new CSharpToCalorConverter(new ConversionOptions
        {
            ParseOptions = new CSharpParseOptions(LanguageVersion.CSharp15,
                preprocessorSymbols: firstBranchActive ? ["FIRST"] : []),
            ValidateRoundTripCSharp = false
        }).Convert("#if FIRST\n" + left + "#else\n" + right + "#endif\n", "Branches.cs");
        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.Equal(0, result.DropCount);
        var frames = RawCSharpFrame.ReadTokens(result.CalorSource!).Select(t => t.Value).OfType<RawCSharpFrame>();
        Assert.Equal(new[] { left, right }, frames.Select(frame =>
        {
            Assert.Equal("union", frame.FeatureName);
            return frame.Code;
        }));
    }
}
