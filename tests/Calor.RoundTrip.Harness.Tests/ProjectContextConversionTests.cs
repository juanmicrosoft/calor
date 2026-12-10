using Calor.Compiler.Migration;
using Calor.RoundTrip.Harness;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.RoundTrip.Harness.Tests;

/// <summary>
/// #1647 part 1: the lossy leg converts with the evaluated project context (sibling sources and
/// references); a file kept whole for its namespace topology first tries the scoped-import
/// projection. The default leg keeps the flagless CLI options (#1586).
/// </summary>
public class ProjectContextConversionTests
{
    private const string Topology = """
        namespace Lib;
        using System.Collections.Generic;
        public class Holder { public List<int> Items { get; } = new(); }
        """;

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "calor-1647-context");
    private static readonly string Source = Path.Combine(Root, "Holder.cs");
    private static readonly string Sibling = Path.Combine(Root, "Other.cs");

    private static ProjectFileParseContext Context() => new(
        new CSharpParseOptions(LanguageVersion.Preview), "Debug", "AnyCPU", "net10.0",
        Path.Combine(Root, "Lib.csproj"), new Dictionary<string, string>(),
        [new ProjectReferenceIdentity(typeof(object).Assembly.Location, [], new Dictionary<string, string>(), "", ""),
         new ProjectReferenceIdentity(Path.Combine(Root, "Other.csproj"), ["global"], new Dictionary<string, string>(), "", "")],
        [], [], new Dictionary<string, string>(), [], [], [], [])
    {
        CompileInputPaths = [Source, Sibling],
    };

    private static IReadOnlyList<SyntaxTree> Trees(ProjectFileParseContext context) =>
    [
        CSharpSyntaxTree.ParseText(Topology, context.ParseOptions, Source),
        CSharpSyntaxTree.ParseText("namespace Lib; public class Other { }", context.ParseOptions, Sibling),
    ];

    private static RoundTripConfig Config(HarnessConversionMode mode) => new()
    {
        ProjectName = "Context", OriginalProjectPath = Root, LibrarySourceRelativePath = ".",
        SolutionOrProjectFile = "Lib.csproj", ConversionMode = mode,
    };

    [Fact]
    public void LossyLeg_SuppliesSiblingsAndAssemblyReferences_AndTriesBothProjections()
    {
        var config = Config(HarnessConversionMode.Lossy);
        var options = new ConversionOptions();

        Assert.True(RoundTripPipeline.ApplyProjectContext(options, config, Context(), Source, Trees));
        Assert.Equal(Sibling, Assert.Single(options.AdditionalSemanticSyntaxTrees).FilePath);
        Assert.Equal(typeof(object).Assembly.Location, Assert.Single(options.References).Path);
        Assert.True(options.ReferencesAreComplete);

        var candidates = RoundTripPipeline.CreateScopedImportConversionOptions(config, Context(),
            PreprocessorConversionMode.SelectActiveBranchLossy, Topology, Source, Trees);
        Assert.Equal(
            [(ConversionFidelity.Lossless, PreprocessorConversionMode.PreserveAllBranches),
             (ConversionFidelity.Lossy, PreprocessorConversionMode.SelectActiveBranchLossy)],
            candidates.Select(candidate => (candidate.Fidelity, candidate.PreprocessorMode)));
        Assert.All(candidates, candidate => Assert.True(candidate.ValidateRoundTripCSharp));
        Assert.Empty(RoundTripPipeline.CreateScopedImportConversionOptions(config, Context(),
            PreprocessorConversionMode.SelectActiveBranchLossy,
            "namespace Lib; public class Plain { }", Source, Trees));
    }

    [Fact]
    public void DefaultLeg_KeepsTheFlaglessCliOptions()
    {
        var config = Config(HarnessConversionMode.Default);
        var options = RoundTripPipeline.CreateHarnessConversionOptions(config, Context());

        Assert.False(RoundTripPipeline.ApplyProjectContext(options, config, Context(), Source, Trees));
        Assert.Empty(options.AdditionalSemanticSyntaxTrees);
        Assert.Empty(options.References);
        Assert.Empty(RoundTripPipeline.CreateScopedImportConversionOptions(config, Context(),
            PreprocessorConversionMode.SelectActiveBranchLossy, Topology, Source, Trees));
    }
}
