namespace Calor.RoundTrip.Harness;

/// <summary>
/// Pre-configured round-trip configs for known target projects.
///
/// Corpus (D-W4.2): the three OSS projects are vendored as SHA-pinned git
/// submodules under <c>bench/corpus/</c> (see <c>bench/corpus/README.md</c> for the
/// pinned commit + release tag + license per project). The former un-pinned
/// external default (<c>~/sources/repos/experimental/github-top10</c>) is gone — an
/// un-pinned corpus is an unreproducible epoch. <c>--projects-dir</c> still overrides
/// the default corpus location.
///
/// Each project's <see cref="RoundTripConfig.TargetFramework"/> is set to a TFM the
/// project declares at its pinned tag — no source
/// retargeting, so the vendored subjects stay verbatim. The corpus's own
/// <c>global.json</c> SDK pins are neutralized in the working copy so every subject
/// builds on the temporary directory's SDK (see <c>RoundTripPipeline</c>).
///
/// Floors (#1586): <c>Minimum*Fraction</c> gate the historical Lossy leg;
/// <c>DefaultModeMinimum*Fraction</c> gate the default-mode leg, which converts with
/// exactly the options <c>calor convert</c> builds with no flags. The default-mode
/// floors are written as kept-files / candidate-files and equal what that leg
/// measured on main when it landed (2026-10-22), so losing a single file fails
/// the leg. Raise them as the converter improves; lowering one needs a reason in
/// the PR that does it.
///
/// <c>StrictCompileMinimum*Fraction</c> gate the strict-compile leg (#1795): default
/// conversion, then the Calor compile with the default contract mode and effects enforced.
/// Only Synthetic runs that leg in CI, so only Synthetic sets them; elsewhere they are 0.
///
/// Member-oracle coverage (#1587) is per file: <c>eng/member-oracle-expected.json</c> lists
/// the files each project must exercise and the member comparisons each made.
/// </summary>
public static class ProjectConfigs
{
    public static RoundTripConfig? Get(string projectName, string projectsDir, string dotnetPath)
    {
        var config = projectName.ToLowerInvariant() switch
        {
            "synthetic" => Synthetic(projectsDir, dotnetPath),
            "synthetic2" => Synthetic2(projectsDir, dotnetPath),
            "synthetic3" => Synthetic3(dotnetPath),
            "mediatr" => MediatR(projectsDir, dotnetPath),
            "serilog" => Serilog(projectsDir, dotnetPath),
            "fluentvalidation" => FluentValidation(projectsDir, dotnetPath),
            _ => null,
        };

        return config;
    }

    public static IReadOnlyList<string> KnownProjects => [.. SyntheticProjects, "MediatR", "Serilog", "FluentValidation"];

    /// <summary>
    /// In-repo synthetic corpus subjects (offline-buildable, no submodules) — the set the Slice-C
    /// task-generation demonstration runs against when the OSS corpus is not checked out.
    /// </summary>
    public static IReadOnlyList<string> SyntheticProjects => ["Synthetic", "Synthetic2", "Synthetic3"];

    internal static IReadOnlyList<string> Net11Projects => ["Synthetic3"];

    internal static async Task<List<string>> DefaultProjectsAsync(string dotnetPath, bool syntheticOnly = false)
    {
        // The checkout's global.json selects the harness SDK, not the subject SDK.
        var (exit, stdout, stderr) = await ProcessRunner.RunAsync(
            dotnetPath, "--version", Path.GetTempPath(), TimeSpan.FromSeconds(30));
        if (exit != 0 || !Version.TryParse(stdout.Trim().Split('-')[0], out var sdk))
            throw new InvalidOperationException($"Cannot determine corpus SDK ({exit}): {stdout} {stderr}");

        Console.WriteLine($"Corpus SDK: {sdk}");
        var projects = syntheticOnly ? SyntheticProjects : KnownProjects;
        if (sdk.Major >= 11)
            return projects.ToList();
        foreach (var project in projects.Intersect(Net11Projects))
            Console.WriteLine($"{project}: N/A (requires .NET 11 SDK)");
        return projects.Except(Net11Projects).ToList();
    }

    /// <summary>
    /// Default corpus directory: the vendored, SHA-pinned OSS submodules under
    /// <c>bench/corpus/</c> (D-W4.2). Replaces the former un-pinned external
    /// <c>~/sources/repos/experimental/github-top10</c> default. <c>--projects-dir</c>
    /// still overrides it.
    /// </summary>
    public static string DefaultCorpusDir => Path.Combine(FindCalorRoot(), "bench", "corpus");

    private static RoundTripConfig Synthetic3(string dotnetPath) => new()
    {
        ProjectName = "Synthetic3",
        OriginalProjectPath = Path.Combine(FindCalorRoot(), "tests", "Calor.RoundTrip.Synthetic3"),
        LibrarySourceRelativePath = "Features",
        SolutionOrProjectFile = "Features.Tests/Features.Tests.csproj",
        DotnetPath = dotnetPath,
        TargetFramework = "net11.0",
        MinimumCoverageFraction = 1,
        MinimumNativeFraction = 0,
        DefaultModeMinimumCoverageFraction = 1,
        DefaultModeMinimumNativeFraction = 0,
    };

    private static RoundTripConfig Synthetic(string projectsDir, string dotnetPath)
    {
        // The synthetic project lives inside the Calor repo
        var calorRoot = FindCalorRoot();
        var syntheticRoot = Path.Combine(calorRoot, "tests", "Calor.RoundTrip.Synthetic");
        return new RoundTripConfig
        {
            ProjectName = "Synthetic",
            OriginalProjectPath = syntheticRoot,
            LibrarySourceRelativePath = "SyntheticLib",
            SolutionOrProjectFile = "SyntheticLib.Tests/SyntheticLib.Tests.csproj",
            DotnetPath = dotnetPath,
            TargetFramework = "net10.0",
            MinimumCoverageFraction = 0.625,
            MinimumNativeFraction = 0.625,
            DefaultModeMinimumCoverageFraction = 5.0 / 5,
            DefaultModeMinimumNativeFraction = 5.0 / 5,
            // #1795: what the strict-compile leg measured on main when it landed (2026-12-09).
            StrictCompileMinimumCoverageFraction = 5.0 / 5,
            StrictCompileMinimumNativeFraction = 5.0 / 5,
        };
    }

    private static RoundTripConfig Synthetic2(string projectsDir, string dotnetPath)
    {
        // Second in-repo synthetic subject (GeoLib) — a distinct project so the Slice-C
        // demonstration yields eligible tasks across ≥2 projects without the OSS submodules.
        var calorRoot = FindCalorRoot();
        var syntheticRoot = Path.Combine(calorRoot, "tests", "Calor.RoundTrip.Synthetic2");
        return new RoundTripConfig
        {
            ProjectName = "Synthetic2",
            OriginalProjectPath = syntheticRoot,
            LibrarySourceRelativePath = "GeoLib",
            SolutionOrProjectFile = "GeoLib.Tests/GeoLib.Tests.csproj",
            DotnetPath = dotnetPath,
            TargetFramework = "net10.0",
            MinimumCoverageFraction = 0.25,
            MinimumNativeFraction = 0.25,
            DefaultModeMinimumCoverageFraction = 1.0 / 1,
            DefaultModeMinimumNativeFraction = 1.0 / 1,
        };
    }

    private static string FindCalorRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "Calor.sln")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        // Fallback: assume we're running from repo root
        return Directory.GetCurrentDirectory();
    }

    // MediatR — pinned v12.4.1 (fb309026), Apache-2.0 (last Apache release before
    // the v13 commercial relicense). Test project targets net8.0 at this tag; the
    // net8.0 runtime is on hand, so we build/test at net8.0 (no source retarget).
    private static RoundTripConfig MediatR(string projectsDir, string dotnetPath) => new()
    {
        ProjectName = "MediatR",
        OriginalProjectPath = Path.Combine(projectsDir, "MediatR"),
        LibrarySourceRelativePath = "src/MediatR",
        SolutionOrProjectFile = "test/MediatR.Tests/MediatR.Tests.csproj",
        DotnetPath = dotnetPath,
        TargetFramework = "net8.0",
        // Upstream registration limits are static: parallel test collections can overwrite them.
        // Apply the same runner isolation to baseline and candidate without filtering any tests.
        ExtraBuildProperties = "-p:NuGetAudit=false -p:TreatWarningsAsErrors=false "
            + "-p:VSTestCLIRunSettings=xUnit.ParallelizeTestCollections=false",
        MinimumCoverageFraction = 0.55,
        // #1647: the lossy leg converts with project context, so a `namespace X;` + `using`
        // file takes the scoped-import projection again (20 of 32 native; pre-0.30 mark 17).
        MinimumNativeFraction = 20.0 / 32,
        DefaultModeMinimumCoverageFraction = 8.0 / 32,
        DefaultModeMinimumNativeFraction = 5.0 / 32,
        // Preserve the historical classification (jobs 96339235881 and 96334195356).
        // #1448 also observed a raced MaxTypesClosing=100 despite this test setting 0.
        // Strict fixed-attempt evidence still rejects every failure, including this name;
        // serialization is not a waiver for future failures or permission to retry to green.
        ExpectedFlakyTestFullyQualifiedNames =
        [
            "MediatR.Tests.GenericRequestHandlerTests.ShouldThrowExceptionWhenTimeoutOccurs",
        ],
    };

    // Serilog — pinned v4.3.1 (0597ddfb), Apache-2.0. Both library and test target
    // net10.0 natively at this tag, so it round-trips on the pinned .NET 10 SDK
    // with no retargeting.
    private static RoundTripConfig Serilog(string projectsDir, string dotnetPath) => new()
    {
        ProjectName = "Serilog",
        OriginalProjectPath = Path.Combine(projectsDir, "serilog"),
        LibrarySourceRelativePath = "src/Serilog",
        SolutionOrProjectFile = "test/Serilog.Tests/Serilog.Tests.csproj",
        ParseContextProjectFile = "src/Serilog/Serilog.csproj",
        DotnetPath = dotnetPath,
        TargetFramework = "net10.0",
        ExtraBuildProperties = "-p:NuGetAudit=false -p:TreatWarningsAsErrors=false",
        // Known conversion breakers stay visible as denominator failures.
        ExcludePatterns =
        [
            .. RoundTripConfig.DefaultExcludePatterns(),
            "**/Core/Logger.cs",
            "**/Core/Sinks/RestrictedSink.cs",
            "**/Core/Sinks/SecondaryLoggerSink.cs",
            "**/Rendering/ReusableStringWriter.cs",
        ],
        MinimumCoverageFraction = 0.30,
        // #1647: 66 of 112 native with project context (pre-0.30 mark 54).
        MinimumNativeFraction = 66.0 / 112,
        DefaultModeMinimumCoverageFraction = 14.0 / 112,
        DefaultModeMinimumNativeFraction = 10.0 / 112,
    };

    // FluentValidation — pinned 12.1.1 (71b3c60c), Apache-2.0. Library targets
    // net8.0 and the test project targets net8.0;net9.0 at this tag; only net8.0
    // runtime is on hand, so we build/test at net8.0 (no source retarget).
    private static RoundTripConfig FluentValidation(string projectsDir, string dotnetPath) => new()
    {
        ProjectName = "FluentValidation",
        OriginalProjectPath = Path.Combine(projectsDir, "FluentValidation"),
        LibrarySourceRelativePath = "src/FluentValidation",
        SolutionOrProjectFile = "src/FluentValidation.Tests/FluentValidation.Tests.csproj",
        ParseContextProjectFile = "src/FluentValidation/FluentValidation.csproj",
        DotnetPath = dotnetPath,
        TargetFramework = "net8.0",
        ExtraBuildProperties = "-p:NuGetAudit=false -p:TreatWarningsAsErrors=false",
        MinimumCoverageFraction = 0.50,
        // #1647: 84 of 139 native with project context. The pre-0.30 mark (96) is not
        // reached; the remaining namespace-topology files are listed in the #1647 part 1
        // pull request (decision 1, option b, pending maintainer approval).
        MinimumNativeFraction = 84.0 / 139,
        DefaultModeMinimumCoverageFraction = 64.0 / 139,
        DefaultModeMinimumNativeFraction = 5.0 / 139,
    };
}
