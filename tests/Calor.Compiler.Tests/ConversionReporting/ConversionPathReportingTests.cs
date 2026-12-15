using System.Text.Json;
using Calor.Compiler.Mcp;
using Calor.Compiler.Migration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests.ConversionReporting;

/// <summary>
/// 0.25 F6 (#1144): every conversion surface reports the path that actually preserved
/// each member (converter interop, automatic rescue, requested passthrough) with the
/// trigger that fired, or reports the file as refused. Test names carry the registered
/// F6-REPORT case ids. Fixtures are the R0 (#1426) C# inputs in tests/TestData/InteropScope/R0/, plus
/// one inline nullable-array input that still requires round-trip rescue or passthrough.
/// </summary>
public class ConversionPathReportingTests : IDisposable
{
    private const string Fixtures = "tests/TestData/InteropScope/R0/fixtures";

    /// <summary>
    /// A reduced version of RoundTripFailureStandIn: C# only warns (CS8603) when a
    /// `string?` local is returned as `string`, but Calor refuses it (Calor0273), so the
    /// emitted member parses and fails the round trip. 0.30 converts the earlier nullable
    /// array boundary natively. The `#nullable enable` directive keeps the file out of the
    /// oblivious-module certification, which preserves a whole disabled-context file
    /// instead of rescuing one member.
    /// </summary>
    internal const string RoundTripFailure = """
        #nullable enable
        public class G
        {
            public string Build()
            {
                string? cell = Make();
                return cell;
            }
            private static string? Make() => "a";
        }
        """;

    private readonly string _tempDir = Directory.CreateTempSubdirectory("calor-f6-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    // #1132 (0.25 F5) converts F5-ARRAY-01 and F5-ARRAY-02 natively, so they no longer trigger a rescue.
    // These stand-ins keep each id's role: F5-ARRAY-02 a 1-member parse-failure rescue of class Probe,
    // F5-ARRAY-01 a 2-member round-trip-failure rescue. 0.30: the earlier switch-in-array-element and
    // `object[]?` inputs no longer fail (the first stays statement interop, the second converts), so:
    // F5-ARRAY-02 binds an `out var` of a user struct, which the converter lowers to
    // `default(Probe.Cell)`, a form the native parser rejects (Calor0100); F5-ARRAY-01 returns a
    // `string?` local as `string` and dereferences a `string?`, which C# only warns about and Calor
    // refuses. Both keep `#nullable enable` so the member rescue is what reports (see RoundTripFailure).
    private const string ParseFailureStandIn = """
        #nullable enable
        using System;

        public static class Probe
        {
            public struct Cell { public int V; }

            private static bool TryRead(int x, out Cell cell)
            {
                cell = new Cell { V = x };
                return x > 0;
            }

            public static int Pick(int x)
            {
                if (TryRead(x, out var cell))
                    return cell.V;
                return 0;
            }

            public static string Run()
            {
                return "" + Pick(1) + Pick(5);
            }
        }
        """;

    private const string RoundTripFailureStandIn = """
        #nullable enable
        using System;

        public class Grid
        {
            public string Build()
            {
                string? cell = Make();
                return cell;
            }

            private static string? Make() => "a";
        }

        public static class Probe
        {
            public static string Run()
            {
                string? cell = new Grid().Build();
                return "" + cell.Length;
            }
        }
        """;

    private static string Fixture(string id) => id switch
    {
        "F5-ARRAY-02" => ParseFailureStandIn,
        "F5-ARRAY-01" => RoundTripFailureStandIn,
        _ => File.ReadAllText(Path.Combine(CliTestHarness.FindRepoRoot(), Fixtures, id + ".cs.txt"))
    };

    private static ConversionResult Convert(string source, ConversionOptions options) =>
        new CSharpToCalorConverter(options).Convert(source);

    private static void AssertPaths(ConversionResult result, string path, string trigger, string enabledBy, int count)
    {
        var fallbacks = result.Losses.Where(l => l.Feature == "post-validation-fallback").ToList();
        Assert.Equal(count, fallbacks.Count);
        Assert.All(fallbacks, l =>
        {
            Assert.Equal(path, l.Path);
            Assert.Equal(trigger, l.Trigger);
            Assert.Equal(enabledBy, l.EnabledBy);
        });
    }

    // ── Library (F6-REPORT-07, -08, -09, -11, -12 library cells) ──────────

    [Fact]
    public void F6_REPORT_07_LibraryDefault_PreservesRoundTripFailure_WithoutOptIn()
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path));
        var original = CSharpCompilation.Create("PolicyStandIn",
            [CSharpSyntaxTree.ParseText(RoundTripFailure)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var output = new MemoryStream();
        var compiled = original.Emit(output);
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        var result = Convert(RoundTripFailure, new ConversionOptions());

        Assert.True(result.Success);
        Assert.Equal("preserved", result.Paths.Outcome);
        Assert.False(result.Paths.RescueUnusableMembers);
        Assert.False(result.Paths.PassthroughOnError);
        AssertPaths(result, ConversionPath.Rescue, ConversionTrigger.RoundTripFailure,
            ConversionEnabledBy.LosslessFidelity, 1);
    }

    [Fact]
    public void F6_REPORT_12_Library_RescueOnly_PassthroughOnly_Both_AreDistinguished()
    {
        var source = RoundTripFailure;

        var rescue = Convert(source, new ConversionOptions { RescueUnusableMembers = true });
        AssertPaths(rescue, ConversionPath.Rescue, ConversionTrigger.RoundTripFailure, ConversionEnabledBy.RescueUnusableMembers, 1);

        var passthrough = Convert(source, new ConversionOptions { PassthroughOnError = true });
        AssertPaths(passthrough, ConversionPath.Passthrough, ConversionTrigger.RoundTripFailure, ConversionEnabledBy.PassthroughOnError, 1);
        Assert.Equal(1, passthrough.Paths.Passthrough);

        // Precedence: with both on, the rescue would have fired without the request.
        var both = Convert(source, new ConversionOptions { RescueUnusableMembers = true, PassthroughOnError = true });
        AssertPaths(both, ConversionPath.Rescue, ConversionTrigger.RoundTripFailure, ConversionEnabledBy.RescueUnusableMembers, 1);
        Assert.True(both.Paths.PassthroughOnError);
        Assert.Equal("preserved", both.Paths.Outcome);
        Assert.Equal(new Dictionary<string, int> { [ConversionTrigger.RoundTripFailure] = 1 }, both.Paths.Triggers);
    }

    [Fact]
    public void F6_REPORT_12_Library_ParseFailureRescue_IsAutomaticUnderLosslessWhateverTheFlags()
    {
        foreach (var options in new[]
                 {
                     new ConversionOptions(),
                     new ConversionOptions { RescueUnusableMembers = true },
                     new ConversionOptions { PassthroughOnError = true },
                 })
        {
            var result = Convert(Fixture("F5-ARRAY-02"), options);
            Assert.True(result.Success);
            AssertPaths(result, ConversionPath.Rescue, ConversionTrigger.ParseFailure, ConversionEnabledBy.LosslessFidelity, 1);
        }
    }

    [Fact]
    public void F6_REPORT_11_CustomModuleName_NoLongerDisablesRescue()
    {
        var passthrough = Convert(RoundTripFailure, new ConversionOptions { PassthroughOnError = true, ModuleName = "Custom" });
        Assert.True(passthrough.Success);
        AssertPaths(passthrough, ConversionPath.Passthrough, ConversionTrigger.RoundTripFailure, ConversionEnabledBy.PassthroughOnError, 1);

        var rescue = Convert(RoundTripFailure, new ConversionOptions { RescueUnusableMembers = true, ModuleName = "Custom" });
        Assert.True(rescue.Success);
        AssertPaths(rescue, ConversionPath.Rescue, ConversionTrigger.RoundTripFailure, ConversionEnabledBy.RescueUnusableMembers, 1);
        RawFrameAssertions.AssertFramed(rescue.CalorSource);
    }

    [Fact]
    public void F6_REPORT_08_NativeConversion_HasNoPathAttribution()
    {
        var result = Convert(Fixture("F1-REFOUT-01"), new ConversionOptions { RescueUnusableMembers = true, PassthroughOnError = true });

        Assert.True(result.Success);
        Assert.Empty(result.Losses);
        Assert.Equal("native", result.Paths.Outcome);
        Assert.Empty(result.Paths.Triggers);
        Assert.Null(ConversionPathSummary.Describe(result.Losses, "--passthrough"));
    }

    [Fact]
    public void F6_REPORT_09_ConverterInterop_HasNoRescueOrPassthroughAttribution()
    {
        foreach (var options in new[] { new ConversionOptions(), new ConversionOptions { RescueUnusableMembers = true, PassthroughOnError = true } })
        {
            // 0.25 F3 (#847): F3-LOCAL-01 now converts natively; F3-LOCAL-04 holds the
            // local-function shapes outside the native slice, which stay converter interop.
            var result = Convert(Fixture("F3-LOCAL-04"), options);
            Assert.NotEmpty(result.Losses);
            Assert.All(result.Losses, l =>
            {
                Assert.Equal(ConversionPath.Interop, l.Path);
                Assert.Null(l.Trigger);
                Assert.Null(l.EnabledBy);
            });
            Assert.Equal(0, result.Paths.Rescue + result.Paths.Passthrough);
        }
    }

    [Fact]
    public void Library_RoundTripFailure_DefaultPreservationAndRequestedPaths()
    {
        Assert.Equal("preserved", Convert(RoundTripFailure, new ConversionOptions()).Paths.Outcome);
        AssertPaths(Convert(RoundTripFailure, new ConversionOptions { PassthroughOnError = true }),
            ConversionPath.Passthrough, ConversionTrigger.RoundTripFailure, ConversionEnabledBy.PassthroughOnError, 1);
        AssertPaths(Convert(RoundTripFailure, new ConversionOptions { RescueUnusableMembers = true }),
            ConversionPath.Rescue, ConversionTrigger.RoundTripFailure, ConversionEnabledBy.RescueUnusableMembers, 1);
    }

    private const string Destructor = "public class D { public int V = 1; ~D() { V = 0; } }";

    [Fact]
    public void F6_REPORT_12_LossyStandard_PreservationOnlyThroughPassthrough_IsPassthrough()
    {
        // Lossless keeps the destructor as converter interop; lossy drops it; lossy plus
        // passthrough keeps it only because passthrough opened the preservation gate.
        var lossless = Convert(Destructor, new ConversionOptions());
        Assert.Contains(lossless.Losses, l => l.Path == ConversionPath.Interop && l.Trigger == null);

        var lossy = Convert(Destructor, new ConversionOptions { Fidelity = ConversionFidelity.Lossy });
        Assert.DoesNotContain(lossy.Losses, l => l.Path is ConversionPath.Interop or ConversionPath.Passthrough);

        var lossyPassthrough = Convert(Destructor, new ConversionOptions { Fidelity = ConversionFidelity.Lossy, PassthroughOnError = true });
        var kept = Assert.Single(lossyPassthrough.Losses, l => l.Kind == ConversionLossKind.InteropPreserved);
        Assert.Equal(ConversionPath.Passthrough, kept.Path);
        Assert.Equal(ConversionTrigger.UnsupportedConstruct, kept.Trigger);
        Assert.Equal(ConversionEnabledBy.PassthroughOnError, kept.EnabledBy);

        // A later local function can change scope when the declaration becomes a using block.
        const string plain = "public class S { public int M() { using var d = new System.IO.MemoryStream(); return 1; } }";
        const string scoped = "public class S { public int M() { using var d = new System.IO.MemoryStream(); int Local() => 1; return Local(); } }";
        foreach (var passthrough in new[] { false, true })
        {
            var options = new ConversionOptions { Fidelity = ConversionFidelity.Lossy, PassthroughOnError = passthrough };
            var native = Convert(plain, options);
            Assert.True(native.Success);
            Assert.Empty(native.Losses);
            Assert.Equal("native", native.Paths.Outcome);
            Assert.Contains("using d =", native.CalorSource);

            var preserved = Convert(scoped, options);
            var usingKept = preserved.Losses.Where(l => l.Kind == ConversionLossKind.InteropPreserved).ToList();
            Assert.NotEmpty(usingKept);
            Assert.All(usingKept, l =>
            {
                Assert.Equal("using-declaration", l.Feature);
                Assert.Equal(ConversionPath.Interop, l.Path);
                Assert.Null(l.Trigger);
                Assert.Null(l.EnabledBy);
            });
        }

        // An escalated expression is preserved without passthrough too (at the member
        // boundary), so passthrough moving it to the statement boundary is not passthrough.
        const string escalating = "public class P { public int M(int x) { x >>>= 1; return x; } }";
        var lossyEscalation = Convert(escalating, new ConversionOptions { Fidelity = ConversionFidelity.Lossy });
        Assert.Contains(lossyEscalation.Losses, l => l.Path == ConversionPath.Interop);
        var ptEscalation = Convert(escalating, new ConversionOptions { Fidelity = ConversionFidelity.Lossy, PassthroughOnError = true });
        var escalated = ptEscalation.Losses.Where(l => l.Kind == ConversionLossKind.InteropPreserved).ToList();
        Assert.NotEmpty(escalated);
        Assert.All(escalated, l => Assert.Equal(ConversionPath.Interop, l.Path));
    }

    [Fact]
    public void F6_REPORT_12_InterfaceMemberEscalation_UnderLossyPassthrough_StaysInterop()
    {
        const string source = "public interface I { void M(int x = 8 >>> 1); }";
        foreach (var passthrough in new[] { false, true })
        {
            var result = Convert(source, new ConversionOptions { Fidelity = ConversionFidelity.Lossy, PassthroughOnError = passthrough });
            var kept = result.Losses.Where(l => l.Kind == ConversionLossKind.InteropPreserved).ToList();
            Assert.NotEmpty(kept);
            Assert.All(kept, l => Assert.Equal(ConversionPath.Interop, l.Path));
        }
    }

    [Fact]
    public void F6_REPORT_13_StaleGateRead_DoesNotLabelALaterLoss()
    {
        var context = new ConversionContext { Fidelity = ConversionFidelity.Lossy, PassthroughOnError = true };
        Assert.True(context.ShouldPreserveCSharp);
        context.Fidelity = ConversionFidelity.Lossless;
        context.RecordLoss(ConversionLossKind.InteropPreserved, "record", "kept");
        Assert.Equal(ConversionPath.Interop, context.Losses[^1].Path);

        context.Fidelity = ConversionFidelity.Lossy;
        Assert.True(context.ShouldPreserveCSharp);
        context.RecordLoss(ConversionLossKind.Dropped, "x", "dropped");
        context.RecordLoss(ConversionLossKind.InteropPreserved, "record", "kept");
        Assert.Equal(ConversionPath.Interop, context.Losses[^1].Path);
    }

    [Fact]
    public void F6_REPORT_11_ModuleNameAlias_RefusesAmbiguousGlobalAndNamespaceTypes()
    {
        // 0.30: ModuleName is only a file label, so a global Probe keeps the identity
        // `global::Probe` and is never confused with a real Custom.Probe.
        var source = Fixture("F5-ARRAY-02").Replace("public static class Probe", "public static partial class Probe")
            + "\nnamespace Custom { public static partial class Probe { public static int Other() => 1; } }\n";
        Assert.Contains("partial class Probe", source);

        var result = Convert(source, new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy, PassthroughOnError = true, ModuleName = "Custom"
        });

        Assert.DoesNotContain(result.Losses, l => l.Feature == "post-validation-fallback" && l.Description.Contains("Custom.Probe"));

        // Control: without the real Custom.Probe the global Probe is rescued under its own identity.
        var control = Convert(Fixture("F5-ARRAY-02"), new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy, PassthroughOnError = true, ModuleName = "Custom"
        });
        Assert.Contains(control.Losses, l => l.Feature == "post-validation-fallback" && l.Description.Contains("'global::Probe'"));
        Assert.DoesNotContain(control.Losses, l => l.Description.Contains("Custom.Probe"));
    }

    [Fact]
    public void F6_REPORT_13_WithSuccess_RecomputesTheOutcomeFromCounts()
    {
        var preserved = Convert(Fixture("F5-ARRAY-02"), new ConversionOptions()).Paths;
        Assert.Equal("preserved", preserved.Outcome);
        Assert.Equal("refused", preserved.WithSuccess(false).Outcome);
        Assert.Equal("preserved", preserved.WithSuccess(false).WithSuccess(true).Outcome);
        Assert.Equal("native", Convert(Fixture("F1-REFOUT-01"), new ConversionOptions()).Paths.WithSuccess(false).WithSuccess(true).Outcome);
    }

    [Fact]
    public void F6_REPORT_12_Precedence_SelectedBranchLossy_BothOptions_IsPassthrough()
    {
        // Under lossy fidelity only passthrough opens the preservation gate, so even with
        // RescueUnusableMembers on the rescue could not have fired without the request.
        ConversionOptions Options(bool rescue, bool passthrough) => new()
        {
            Fidelity = ConversionFidelity.Lossy,
            PreprocessorMode = PreprocessorConversionMode.SelectActiveBranchLossy,
            RescueUnusableMembers = rescue,
            PassthroughOnError = passthrough
        };

        Assert.Equal("refused", Convert(RoundTripFailure, Options(rescue: true, passthrough: false)).Paths.Outcome);
        AssertPaths(Convert(RoundTripFailure, Options(rescue: true, passthrough: true)),
            ConversionPath.Passthrough, ConversionTrigger.RoundTripFailure, ConversionEnabledBy.PassthroughOnError, 1);
    }

    [Fact]
    public async Task F6_REPORT_07_LibraryMissingFile_ReportsTheConfiguredOptions()
    {
        var result = await new CSharpToCalorConverter(new ConversionOptions { RescueUnusableMembers = true, PassthroughOnError = true })
            .ConvertFileAsync(Path.Combine(_tempDir, "missing.cs"));

        Assert.Equal("refused", result.Paths.Outcome);
        Assert.True(result.Paths.RescueUnusableMembers);
        Assert.True(result.Paths.PassthroughOnError);
    }

    // ── CLI convert (F6-REPORT-01, -02, -03, -10, -12 CLI cells) ──────────

    private (int Exit, string Out, string Err) Cli(string source, params string[] flags)
        => CliNamed($"In{Guid.NewGuid():N}.cs", source, flags);

    /// <summary>Runs <c>calor convert</c> on a file given by its relative name, as a user would type it.</summary>
    private (int Exit, string Out, string Err) CliNamed(string fileName, string source, params string[] flags)
    {
        var dir = Path.Combine(_tempDir, "cli" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, fileName), source);
        return CliTestHarness.RunCli(dir, ["convert", fileName, "-o", Path.ChangeExtension(fileName, ".calr"), .. flags]);
    }

    private static JsonElement Data(string stdout) => JsonDocument.Parse(stdout).RootElement.GetProperty("data");

    private (string Output, string Calor) ConvertDefault(string source)
    {
        File.WriteAllText(Path.Combine(_tempDir, "In.cs"), source);
        var (exit, stdout, stderr) = CliTestHarness.RunCli(_tempDir, "convert", "In.cs");
        Assert.True(exit == 0, stderr);
        return (stdout, File.ReadAllText(Path.Combine(_tempDir, "In.calr")));
    }

    private string EmitConvertedCSharp()
    {
        var (exit, _, stderr) = CliTestHarness.RunCli(_tempDir, "convert", "In.calr", "-o", "Out.cs");
        Assert.True(exit == 0, stderr);
        return File.ReadAllText(Path.Combine(_tempDir, "Out.cs"));
    }

    [Fact]
    public void DefaultConvert_TupleAlias_RoundTripsNamedFieldsWithoutRawCSharp()
    {
        const string alias = "using Point = (int X, int Y)";
        var (_, calor) = ConvertDefault($"{alias};\npublic class C {{ public int Read(Point p) => p.X; }}");
        Assert.DoesNotContain("raw ", calor);
        Assert.Contains(alias, calor);

        var emitted = EmitConvertedCSharp();
        Assert.Contains(alias + ";", emitted);
        Assert.Contains("Read(Point p)", emitted);
        Assert.Contains("return p.X;", emitted);
    }

    [Theory]
    [InlineData("", 5)]
    [InlineData("2", 2)]
    public void DefaultConvert_LambdaDefault_PreservesDeclarationAndInvocation(string argument, int expected)
    {
        var (output, calor) = ConvertDefault($$"""
            public class C
            {
                public int Read() { var f = (int x = 5) => x; return f({{argument}}); }
                public int Normal() { var g = (int x) => x; return g(3); }
            }
            """);
        Assert.Contains("[default-lambda-parameter]", output);
        Assert.Contains("raw member:default-lambda-parameter:", calor);
        Assert.Contains("var f = (int x = 5) => x;", calor);
        Assert.Contains($"return f({argument})", calor);
        Assert.Contains("let g = (int:x) => x", calor);
        Assert.Equal(expected, InvokeConverted("Read"));
    }

    [Fact]
    public void DefaultConvert_LambdaDefault_ExpressionBodiedMemberRetainsDelegateMetadata()
    {
        const string method = "public System.Delegate Make() => static (int a, int b = 7) => a + b;";
        var (_, calor) = ConvertDefault($"public class C {{ {method} }}");
        Assert.Contains("raw member:default-lambda-parameter:Method:", calor);
        Assert.Contains(method, calor);
        var lambda = Assert.IsAssignableFrom<Delegate>(InvokeConverted("Make"));
        var parameters = lambda.GetType().GetMethod("Invoke")!.GetParameters();
        Assert.False(parameters[0].IsOptional);
        Assert.True(parameters[1].IsOptional);
        Assert.Equal(7, parameters[1].DefaultValue);
    }

    private object? InvokeConverted(string method)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Lambda" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(EmitConvertedCSharp())], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var type = System.Reflection.Assembly.Load(stream.ToArray()).GetType("C")!;
        return type.GetMethod(method)!.Invoke(Activator.CreateInstance(type), null);
    }

    [Fact]
    public void F6_REPORT_01_CliNoFlags_NamesAutomaticRescue_NotPassthrough()
    {
        var (exit, stdout, stderr) = Cli(Fixture("F5-ARRAY-01"));

        Assert.True(exit == 0, stderr);
        Assert.DoesNotContain("via --passthrough", stdout);
        Assert.Contains("Preservation paths: 2 by automatic rescue (round-trip-failure: 2; no passthrough request needed)", stdout);
        Assert.Contains("[rescue: round-trip-failure]", stdout);
    }

    [Fact]
    public void F6_REPORT_02_CliJson_RecordsTheTrigger_ForNoFlagAndPassthroughRuns()
    {
        foreach (var flags in new[] { new[] { "--format", "json" }, new[] { "--format", "json", "--passthrough" } })
        {
            var (exit, stdout, stderr) = Cli(Fixture("F5-ARRAY-01"), flags);
            Assert.True(exit == 0, stderr);
            var data = Data(stdout);
            var paths = data.GetProperty("conversionPaths");
            Assert.Equal(2, paths.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("preserved", paths.GetProperty("outcome").GetString());
            Assert.Equal(2, paths.GetProperty("rescue").GetInt32());
            Assert.Equal(0, paths.GetProperty("passthrough").GetInt32());
            Assert.True(paths.GetProperty("rescueUnusableMembers").GetBoolean());
            Assert.Equal(flags.Contains("--passthrough"), paths.GetProperty("passthroughOnError").GetBoolean());
            foreach (var loss in data.GetProperty("losses").EnumerateArray())
            {
                Assert.Equal("rescue", loss.GetProperty("path").GetString());
                Assert.Equal("round-trip-failure", loss.GetProperty("trigger").GetString());
                Assert.Equal("rescueUnusableMembers", loss.GetProperty("enabledBy").GetString());
            }
        }
    }

    /// <summary>The runnable example quoted on website/content/cli/convert.mdx.</summary>
    [Fact]
    public void F6_REPORT_12_CliWebsiteExample_MatchesTheDocumentedOutput()
    {
        const string counter = "public class Counter\n{\n    private static int count;\n    private static int Count { get { return count; } set { count = value; } }\n\n    public int Next() { Count = Count + 1; return Count; }\n}\n";

        var (exit, stdout, stderr) = CliNamed("Counter.cs", counter);
        Assert.True(exit == 0, stderr);
        Assert.DoesNotContain("post-validation-fallback", stdout);
        Assert.DoesNotContain("Preservation paths:", stdout);

        var (_, json, _) = Cli(counter, "--format", "json");
        var paths = Data(json).GetProperty("conversionPaths");
        Assert.Equal("native", paths.GetProperty("outcome").GetString());
        Assert.Equal(0, paths.GetProperty("rescue").GetInt32());
        Assert.Empty(paths.GetProperty("triggers").EnumerateObject());
        Assert.False(paths.GetProperty("passthroughOnError").GetBoolean());
    }

    [Fact]
    public void F6_REPORT_10_CliRefusal_ExitsOne_AndReportsRefused()
    {
        var (exit, stdout, stderr) = Cli("public class Broken { public int M( { }", "--format", "json");

        Assert.Equal(1, exit);
        // #1609: the refusal now names its only allowed cause, input that does not parse.
        Assert.Contains("Conversion refused; no output written: the input C# does not parse", stderr);
        Assert.Equal("refused", Data(stdout).GetProperty("conversionPaths").GetProperty("outcome").GetString());
    }

    [Fact]
    public void F6_REPORT_10_CliRejectsRemovedLossyFlags()
    {
        foreach (var flag in new[] { "--lossy", "--select-active-preprocessor-branch-lossy" })
        {
            var (exit, _, stderr) = Cli(RoundTripFailure, flag);
            Assert.Equal(1, exit);
            Assert.Contains($"Unrecognized command or argument '{flag}'", stderr);
        }
    }

    [Fact]
    public void F6_REPORT_10_CliWriteFailure_KeepsLossesAndReportsRefused()
    {
        // The output path is an existing directory, so the write fails after conversion.
        var dir = Path.Combine(_tempDir, "w" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "Out.calr"));
        File.WriteAllText(Path.Combine(dir, "In.cs"), RoundTripFailure);

        var (exit, stdout, _) = CliTestHarness.RunCli(dir, "convert", "In.cs", "-o", "Out.calr", "--format", "json");

        Assert.Equal(1, exit);
        var data = Data(stdout);
        Assert.False(data.GetProperty("success").GetBoolean());
        Assert.Equal("refused", data.GetProperty("conversionPaths").GetProperty("outcome").GetString());
        Assert.Equal("rescue", data.GetProperty("losses")[0].GetProperty("path").GetString());
    }

    [Fact]
    public void F6_REPORT_08_CliNative_PrintsNoPathLine()
    {
        var (exit, stdout, stderr) = Cli(Fixture("F1-REFOUT-01"));

        Assert.True(exit == 0, stderr);
        Assert.DoesNotContain("Preservation paths", stdout);
    }

    // ── MCP calor_convert (F6-REPORT-03, -10, -11, -13) ──────────────────

    private static async Task<(bool IsError, JsonElement Payload)> Mcp(string tool, object arguments)
    {
        var (isError, text) = await McpText(tool, arguments);
        return (isError, JsonDocument.Parse(text).RootElement);
    }

    private static async Task<(bool IsError, string Text)> McpText(string tool, object arguments)
    {
        var request = new JsonRpcRequest
        {
            Id = JsonDocument.Parse("1").RootElement,
            Method = "tools/call",
            Params = JsonSerializer.SerializeToElement(new { name = tool, arguments })
        };
        var response = await new McpMessageHandler().HandleRequestAsync(request);
        var result = JsonSerializer.SerializeToElement(response!.Result, McpJsonOptions.Default);
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        var isError = result.TryGetProperty("isError", out var e) && e.GetBoolean();
        return (isError, text);
    }

    [Fact]
    public async Task F6_REPORT_03_McpDefault_PreservesWithoutPassthrough()
    {
        var (interopError, interopPayload) = await Mcp("calor_convert", new { source = Fixture("F4-ITER-01") });
        Assert.False(interopError);
        var iteratorPaths = interopPayload.GetProperty("lossSummary").GetProperty("paths");
        Assert.Equal("preserved", iteratorPaths.GetProperty("outcome").GetString());
        Assert.Equal(2, iteratorPaths.GetProperty("interop").GetInt32());
        Assert.Equal(0, iteratorPaths.GetProperty("rescue").GetInt32() + iteratorPaths.GetProperty("passthrough").GetInt32());

        var (defaultError, defaultPayload) = await Mcp("calor_convert", new { source = RoundTripFailure });
        Assert.False(defaultError);
        var defaultPaths = defaultPayload.GetProperty("lossSummary").GetProperty("paths");
        Assert.Equal("preserved", defaultPaths.GetProperty("outcome").GetString());
        Assert.False(defaultPaths.GetProperty("rescueUnusableMembers").GetBoolean());

        var (ptError, ptPayload) = await Mcp("calor_convert", new { source = RoundTripFailure, passthroughOnError = true });
        Assert.False(ptError);
        var summary = ptPayload.GetProperty("lossSummary");
        Assert.Equal(1, summary.GetProperty("paths").GetProperty("passthrough").GetInt32());
        foreach (var location in summary.GetProperty("locations").EnumerateArray())
        {
            Assert.Equal("passthrough", location.GetProperty("path").GetString());
            Assert.Equal("round-trip-failure", location.GetProperty("trigger").GetString());
            Assert.Equal("passthroughOnError", location.GetProperty("enabledBy").GetString());
        }
    }

    [Fact]
    public async Task F6_REPORT_11_McpPassthroughWithCustomModuleName_Rescues()
    {
        var (isError, payload) = await Mcp("calor_convert",
            new { source = RoundTripFailure, passthroughOnError = true, moduleName = "Custom" });

        Assert.False(isError);
        Assert.Equal(1, payload.GetProperty("lossSummary").GetProperty("paths").GetProperty("passthrough").GetInt32());
    }

    /// <summary>The example quoted on website/content/cli/mcp.mdx, with and without passthroughOnError.</summary>
    [Fact]
    public async Task F6_REPORT_13_McpWebsiteExample_MatchesTheDocumentedPayload()
    {
        const string source = "public class G { static int p; static int P { get { return p; } set { p = value; } } public int M(int x) { P = x; return P; } }";

        var (ptError, ptPayload) = await Mcp("calor_convert", new { source, passthroughOnError = true });
        Assert.False(ptError);
        var paths = ptPayload.GetProperty("lossSummary").GetProperty("paths");
        Assert.Equal("native", paths.GetProperty("outcome").GetString());
        Assert.Equal(0, paths.GetProperty("passthrough").GetInt32());
        Assert.Empty(paths.GetProperty("triggers").EnumerateObject());
        Assert.False(paths.GetProperty("rescueUnusableMembers").GetBoolean());
        Assert.True(paths.GetProperty("passthroughOnError").GetBoolean());

        var (defaultError, defaultPayload) = await Mcp("calor_convert", new { source });
        Assert.False(defaultError);
        Assert.Equal("native", defaultPayload.GetProperty("lossSummary").GetProperty("paths").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task F6_REPORT_11_McpInputPath_DerivedModuleName_Rescues()
    {
        var input = Path.Combine(_tempDir, "IterBag.cs");
        File.WriteAllText(input, RoundTripFailure);

        var (isError, payload) = await Mcp("calor_convert", new { inputPath = input, passthroughOnError = true });

        Assert.False(isError);
        Assert.Equal(1, payload.GetProperty("lossSummary").GetProperty("paths").GetProperty("passthrough").GetInt32());
    }

    [Fact]
    public async Task F6_REPORT_13_McpValidateAndRoundtripModes_CarryPaths()
    {
        var (_, validate) = await Mcp("calor_convert", new { source = Fixture("F5-ARRAY-02"), mode = "validate" });
        var validatePaths = validate.GetProperty("lossSummary").GetProperty("paths");
        Assert.Equal(1, validatePaths.GetProperty("rescue").GetInt32());

        var (_, roundtrip) = await Mcp("calor_convert", new { source = RoundTripFailure, mode = "roundtrip", passthroughOnError = true });
        var location = Assert.Single(roundtrip.GetProperty("lossSummary").GetProperty("locations").EnumerateArray());
        Assert.Equal("passthrough", location.GetProperty("path").GetString());
        Assert.Equal("round-trip-failure", location.GetProperty("trigger").GetString());
    }

    [Fact]
    public async Task F6_REPORT_13_McpInteropLocation_HasPathButNoTrigger()
    {
        // 0.25 F3 (#847): F3-LOCAL-04 (out-of-slice local functions) stays interop.
        var (isError, payload) = await Mcp("calor_convert", new { source = Fixture("F3-LOCAL-04") });

        Assert.False(isError);
        Assert.NotEmpty(payload.GetProperty("lossSummary").GetProperty("locations").EnumerateArray());
        foreach (var location in payload.GetProperty("lossSummary").GetProperty("locations").EnumerateArray())
        {
            Assert.Equal("interop", location.GetProperty("path").GetString());
            Assert.False(location.TryGetProperty("trigger", out _));
        }
    }

    // ── Project migration: CLI migrate, MCP calor_migrate, calor_batch (F6-REPORT-04, -05, -06) ──

    private string Project(params string[] fixtureIds)
    {
        var dir = Path.Combine(_tempDir, "proj" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        // Each fixture declares Probe (and some share helper type names); suffix every
        // identifier that could collide so a failure comes only from the fixture itself.
        foreach (var id in fixtureIds)
        {
            var suffix = id.Replace("-", "");
            var text = Fixture(id);
            foreach (var name in new[] { "Probe", "Bag", "Grid" })
                text = System.Text.RegularExpressions.Regex.Replace(text, $@"\b{name}\b", name + suffix);
            File.WriteAllText(Path.Combine(dir, suffix + ".cs"), text);
        }
        return dir;
    }

    private string ProjectWithRoundTripFailure(params string[] fixtureIds)
    {
        var dir = Project(fixtureIds);
        File.WriteAllText(Path.Combine(dir, "RoundTripFailure.cs"), RoundTripFailure);
        return dir;
    }

    private static JsonElement FileEntry(JsonElement files, string fixtureId) =>
        files.EnumerateArray().Single(f =>
            (f.TryGetProperty("path", out var p) ? p : f.GetProperty("sourcePath")).GetString()!
                .EndsWith(fixtureId.Replace("-", "") + ".cs", StringComparison.Ordinal));

    [Fact]
    public void F6_REPORT_04_CliMigrate_ReportsBothValidationRescues()
    {
        var dir = ProjectWithRoundTripFailure("F5-ARRAY-02");

        var (exit, stdout, _) = CliTestHarness.RunCli(dir, "migrate", dir, "--skip-verify", "--skip-analyze");

        Assert.Equal(0, exit);
        Assert.Contains("Preservation paths: 2 by automatic rescue (parse-failure: 1, round-trip-failure: 1; no passthrough request needed)", stdout);
        Assert.DoesNotContain("Failed: 2", stdout);
        Assert.Equal(2, Directory.GetFiles(dir, "*.calr").Length);
    }

    [Fact]
    public async Task F6_REPORT_06_McpBatch_SuccessfulProject_ReportsRescueAndNative()
    {
        // Fixtures each declare Probe, so the native file is inline to keep the project compiling.
        var dir = Project("F5-ARRAY-02");
        File.WriteAllText(Path.Combine(dir, "F1REFOUT01.cs"), "public static class Plain { public static int One() => 1; }");

        var (isError, payload) = await Mcp("calor_batch", new { action = "convert", projectPath = dir, dryRun = true });

        Assert.False(isError);
        var files = payload.GetProperty("files");
        var rescued = FileEntry(files, "F5-ARRAY-02").GetProperty("conversionPaths");
        Assert.Equal("preserved", rescued.GetProperty("outcome").GetString());
        Assert.Equal(1, rescued.GetProperty("rescue").GetInt32());
        Assert.Equal("native", FileEntry(files, "F1-REFOUT-01").GetProperty("conversionPaths").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task F6_REPORT_11_McpBatch_ModuleNameOverride_KeepsParseFailureRescue()
    {
        var dir = Project("F5-ARRAY-02");

        var (isError, payload) = await Mcp("calor_batch",
            new { action = "convert", projectPath = dir, dryRun = true, moduleNameOverride = "Custom" });

        Assert.False(isError);
        var paths = FileEntry(payload.GetProperty("files"), "F5-ARRAY-02").GetProperty("conversionPaths");
        Assert.Equal("preserved", paths.GetProperty("outcome").GetString());
        Assert.Equal(1, paths.GetProperty("rescue").GetInt32());
    }

    [Fact]
    public async Task F6_REPORT_06_McpBatchSummaryMode_ReportsPaths()
    {
        var dir = ProjectWithRoundTripFailure("F5-ARRAY-02");

        var (_, payload) = await Mcp("calor_batch", new { action = "convert", projectPath = dir, dryRun = true, summary = true });

        Assert.Equal("Preservation paths: 2 by automatic rescue (parse-failure: 1, round-trip-failure: 1; no passthrough request needed)",
            payload.GetProperty("preservationPaths").GetString());
        Assert.Empty(payload.GetProperty("failedFiles").EnumerateArray());
    }

    [Fact]
    public async Task F6_REPORT_06_McpBatchAbort_KeepsPreservationPaths()
    {
        var dir = ProjectWithRoundTripFailure("F5-ARRAY-02");
        File.WriteAllText(Path.Combine(dir, "Malformed.cs"), "public class Malformed { void M( }");

        var (isError, payload) = await Mcp("calor_batch", new { action = "convert", projectPath = dir, dryRun = true, skipOnError = false });

        Assert.True(isError);
        Assert.StartsWith("Batch aborted (skipOnError=false)", payload.GetProperty("error").GetString());
        Assert.Equal("Preservation paths: 2 by automatic rescue (parse-failure: 1, round-trip-failure: 1; no passthrough request needed)",
            payload.GetProperty("preservationPaths").GetString());
        var rescued = FileEntry(payload.GetProperty("files"), "F5-ARRAY-02").GetProperty("conversionPaths");
        Assert.Equal(1, rescued.GetProperty("rescue").GetInt32());
        Assert.Equal("preserved", rescued.GetProperty("outcome").GetString());
    }

    [Fact]
    public void F6_REPORT_04_CliMigrateMarkdown_NamesEachPreservationPath()
    {
        var dir = ProjectWithRoundTripFailure("F5-ARRAY-02");
        var md = Path.Combine(_tempDir, $"r{Guid.NewGuid():N}.md");

        Assert.Equal(0, CliTestHarness.RunCli(dir, "migrate", dir, "--skip-verify", "--skip-analyze", "--report", md).ExitCode);

        var report = File.ReadAllText(md);
        Assert.Contains("round-trip-failure", report);
        Assert.Contains("  - rescue (parse-failure, enabled by lossless-fidelity): Converted Calor for 'global::ProbeF5ARRAY02'", report);
    }

    [Fact]
    public void F6_REPORT_04_CliMigrateReports_MarkdownAndJsonCarryPaths()
    {
        var dir = Project("F5-ARRAY-02");
        var md = Path.Combine(_tempDir, $"r{Guid.NewGuid():N}.md");
        var json = Path.Combine(_tempDir, $"r{Guid.NewGuid():N}.json");

        Assert.Equal(0, CliTestHarness.RunCli(dir, "migrate", dir, "--skip-verify", "--skip-analyze", "--report", md).ExitCode);
        Assert.Contains("Preservation paths: 1 by automatic rescue (parse-failure: 1", File.ReadAllText(md));

        Assert.Equal(0, CliTestHarness.RunCli(dir, "migrate", dir, "--skip-verify", "--skip-analyze", "--report", json).ExitCode);
        var file = JsonDocument.Parse(File.ReadAllText(json)).RootElement.GetProperty("data").GetProperty("fileResults")[0];
        Assert.Equal("preserved", file.GetProperty("conversionPaths").GetProperty("outcome").GetString());
        var loss = file.GetProperty("losses")[0];
        Assert.Equal("rescue", loss.GetProperty("path").GetString());
        Assert.Equal("parse-failure", loss.GetProperty("trigger").GetString());
    }

    [Fact]
    public async Task F6_REPORT_05_McpMigrate_ReportsPerFilePaths_IncludingRefusal()
    {
        var dir = ProjectWithRoundTripFailure("F5-ARRAY-02");

        var (_, payload) = await Mcp("calor_migrate", new { projectPath = dir, phase = "convert" });
        var files = payload.GetProperty("perFile");

        var rescued = FileEntry(files, "F5-ARRAY-02");
        Assert.Equal(1, rescued.GetProperty("conversionPaths").GetProperty("rescue").GetInt32());
        var loss = rescued.GetProperty("losses")[0];
        Assert.Equal("rescue", loss.GetProperty("path").GetString());
        Assert.Equal("parse-failure", loss.GetProperty("trigger").GetString());
        Assert.Equal("lossless-fidelity", loss.GetProperty("enabledBy").GetString());

        var refused = FileEntry(files, "RoundTripFailure");
        Assert.Equal("preserved", refused.GetProperty("conversionPaths").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task F6_REPORT_06_McpBatch_PartialFailure_ReportsEachFilesPath_WithAndWithoutPassthrough()
    {
        var dir = ProjectWithRoundTripFailure("F5-ARRAY-02");
        // 0.30: project conversion defers the C# round trip, so it does not certify an oblivious
        // module, and F1-REFOUT-01's oblivious string arguments to Dictionary.TryGetValue fail
        // Calor0274 (whole-file preservation). The native file is inline, as in the test above.
        File.WriteAllText(Path.Combine(dir, "F1REFOUT01.cs"), "public static class Plain { public static int One() => 1; }");

        foreach (var passthroughOnError in new[] { false, true })
        {
            var (isError, payload) = await Mcp("calor_batch",
                new { action = "convert", projectPath = dir, dryRun = true, passthroughOnError });
            Assert.False(isError);
            var files = payload.GetProperty("files");

            var rescued = FileEntry(files, "F5-ARRAY-02").GetProperty("conversionPaths");
            Assert.Equal(1, rescued.GetProperty("rescue").GetInt32());
            Assert.Equal(1, rescued.GetProperty("triggers").GetProperty("parse-failure").GetInt32());
            Assert.Equal(passthroughOnError, rescued.GetProperty("passthroughOnError").GetBoolean());

            var refused = FileEntry(files, "RoundTripFailure").GetProperty("conversionPaths");
            Assert.Equal("preserved", refused.GetProperty("outcome").GetString());

            Assert.Equal("preserved", rescued.GetProperty("outcome").GetString());
            var native = FileEntry(files, "F1-REFOUT-01").GetProperty("conversionPaths");
            Assert.Equal("native", native.GetProperty("outcome").GetString());
            Assert.Equal(0, native.GetProperty("interop").GetInt32() + native.GetProperty("rescue").GetInt32());
        }
    }
}
