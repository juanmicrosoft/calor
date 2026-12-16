using Calor.RoundTrip.Harness.TaskGen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static Calor.RoundTrip.Harness.TaskGen.GuardCensusCommand;

namespace Calor.RoundTrip.Harness.Tests;

public class GuardCensusTests
{
    private static GuardCensus.Site[] Scan(string source, string status = "native") =>
        LooseSources(new() { ["Test.cs"] = source }, new Dictionary<string, string> { ["Test.cs"] = status });

    [Fact]
    public void Synthetic_library_counts_only_conditional_throws()
    {
        var library = Path.GetFullPath("../../../../Calor.RoundTrip.Synthetic/SyntheticLib", AppContext.BaseDirectory);
        var files = Directory.GetFiles(library, "*.cs").ToDictionary(p => Path.GetFileName(p), File.ReadAllText);
        var sites = LooseSources(files, files.Keys.ToDictionary(p => p, _ => "native"));
        Assert.Equal(["System.ArgumentException", "System.ArgumentException", "System.ArgumentNullException",
            "System.ArgumentOutOfRangeException", "System.DivideByZeroException"], sites.Select(g => g.Exception).Order());
        Assert.DoesNotContain(sites, g => g.Path == "DateHelper.cs" && g.Line == 41);
        Assert.Contains("DateHelper.DaysInMonth", Assert.Single(sites, g => g.Liftable).Member);
    }

    [Fact]
    public void Only_wide_includes_interface_message_and_system_helper_but_not_actual_value()
    {
        var sites = Scan("""
            interface I { void F(int x); }
            class C : I {
                public void F(int x) { if (x < 0) throw new ArgumentOutOfRangeException(nameof(x)); }
                void G(int x) { if ((x < 0)) throw new ArgumentOutOfRangeException(message: "negative", paramName: "x"); }
                void H(int x) { if (x < 0) throw new ArgumentOutOfRangeException("x", x, null); }
                void J(int x) => ArgumentOutOfRangeException.ThrowIfNegative(x);
            }
            """);
        Assert.DoesNotContain(sites, g => g.Liftable);
        Assert.Equal([true, true, false, true], sites.Select(g => g.LiftableWide));
        Assert.Equal("interface implementation", sites[0].Dispatch);
        Assert.True(sites[1].CustomMessage);
        Assert.Equal("throw-helper", sites[3].Shape);
    }

    [Fact]
    public void Project_helper_resolves_forwarded_name_at_call_site()
    {
        var sites = Scan("""
            class C {
                static void Validate(int value, string name) {
                    if (value < 0) throw new ArgumentOutOfRangeException(name);
                }
                void Run(int x) {
                    Validate(x, nameof(x));
                    Validate(x, "other");
                }
            }
            """);
        var wide = Assert.Single(sites, site => site.LiftableWide);
        Assert.Equal("project-helper", wide.Shape);
        Assert.False(wide.Liftable);
        Assert.Equal(["int"], wide.ParamTypes);
    }

    [Fact]
    public void Captured_parameters_are_pure_but_not_liftable_in_nested_members_or_projected_calls()
    {
        var sites = Scan("""
            class C {
                void Run(int outerLimit) {
                    void Local(int x) {
                        if (x < outerLimit) throw new ArgumentOutOfRangeException(nameof(x));
                    }
                    Action<int> check = x => {
                        if (x < outerLimit) throw new ArgumentOutOfRangeException(nameof(x));
                    };
                    void Wrapper(int x) => Validate(x, outerLimit);
                }
                static void Validate(int x, int limit) {
                    if (x < limit) throw new ArgumentOutOfRangeException(nameof(x));
                }
            }
            """);
        Assert.Equal(["local function", "lambda", "local function", "method"], sites.Select(g => g.Container));
        Assert.All(sites, g => Assert.True(g.Dominating));
        Assert.Same(sites[3], Assert.Single(sites, g => g.LiftableWide));
    }

    [Fact]
    public void Nested_helpers_project_only_applicable_checks_and_forward_reordered_names()
    {
        var sites = Scan("""
            class C {
                void Run(int x, string s) {
                    Wrapper(nameof(x), x, "fixed");
                    Wrapper("wrong", x, "fixed");
                    Wrapper(nameof(x), x, s);
                }
                static void Wrapper(string label, int n, string text) => Validate(text, n, label);
                static void Validate(string text, int value, string paramName) {
                    if (text == null) throw new ArgumentNullException(nameof(text), "missing");
                    if (value < 0) throw new ArgumentOutOfRangeException(paramName);
                }
            }
            """);
        var calls = sites.Where(g => g.Member.Contains("Run(")).ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal("System.ArgumentOutOfRangeException", calls[0].Exception);
        Assert.False(calls[0].NullGuard);
        Assert.False(calls[0].CustomMessage);
        Assert.Same(calls[0], Assert.Single(calls, g => g.LiftableWide));
        Assert.True(calls[2].NullGuard);
        Assert.Equal(["int", "string"], calls[2].ParamTypes);
    }

    [Fact]
    public void Project_helpers_map_only_tested_arguments_and_respect_body_boundaries()
    {
        var sites = Scan("""
            class C {
                void F(string name, int x) {
                    Check(name, x);
                    Check("fixed", x);
                    if (x < 0) throw new ArgumentOutOfRangeException(nameof(x));
                    Func<string,string> f = s => s ?? throw new ArgumentNullException(nameof(s));
                    void Local(int z) { if (x < 0) throw new Exception(); }
                }
                static void Check(string p, int ignored) => ArgumentNullException.ThrowIfNull(p);
            }
            """);
        Assert.Equal(["project-helper", "if-throw", "coalesce-throw", "throw-helper"], sites.Select(g => g.Shape));
        Assert.Equal(["string"], sites[0].ParamTypes);
        Assert.Contains("Check", sites[0].Helper);
        Assert.True(sites[0].NullGuard);
        Assert.False(sites[1].Leading);
        Assert.True(sites[1].Dominating);
        Assert.Equal("lambda", sites[2].Container);
        Assert.True(sites[2].NullGuard);
    }

    [Fact]
    public void Member_ownership_and_null_tests_use_bound_symbols()
    {
        var sites = Scan("""
            class C {
                public C(string s) { if (s is null) throw new ArgumentNullException(nameof(s)); }
                public string Name {
                    set { if (string.IsNullOrEmpty(value)) throw new ArgumentException(nameof(value)); }
                }
                public static C operator +(C x, int y) {
                    if (ReferenceEquals(x, null)) throw new ArgumentNullException(nameof(x));
                    return x;
                }
                public virtual void M(int x) {
                    if (x < 0) throw new ArgumentOutOfRangeException(nameof(x));
                    void Check(int x) { if (x < 0) throw new ArgumentOutOfRangeException(nameof(x)); x++; }
                    ObjectDisposedException.ThrowIf(false, x);
                }
            }
            """);
        Assert.Equal(["constructor", "accessor", "operator", "method", "local function"], sites.Select(g => g.Container));
        Assert.All(sites.Take(3), g => Assert.True(g.Dominating && g.NullGuard));
        Assert.True(sites[3].LiftableWide);
        Assert.False(sites[3].Liftable);
        Assert.True(sites[4].ParamWritten);
    }

    [Fact]
    public void Writes_calls_nesting_and_preservation_exclude_lifting()
    {
        const string source = """
            class C {
                void F(int x, int y, int z) {
                    if (x < 0) throw new ArgumentOutOfRangeException(nameof(x));
                    if (y < 0) throw new ArgumentOutOfRangeException(nameof(y));
                    if (Math.Abs(z) > 7) throw new ArgumentOutOfRangeException(nameof(z));
                    if (z > 0) { if (z > 9) throw new ArgumentOutOfRangeException(nameof(z)); }
                    Interlocked.Increment(ref x);
                }
            }
            """;
        var sites = Scan(source);
        Assert.True(sites[0].ParamWritten);
        Assert.True(sites[1].Leading);
        Assert.Same(sites[1], Assert.Single(sites, g => g.LiftableWide));
        Assert.False(sites[2].Dominating);
        Assert.False(sites[3].Dominating);
        Assert.DoesNotContain(Scan(source, "partly_preserved"), g => g.LiftableWide);
    }

    private static GuardCensus.Site[] LooseSources(Dictionary<string, string> sources,
        IReadOnlyDictionary<string, string> classes)
    {
        var trees = sources.ToDictionary(p => p.Key, p => CSharpSyntaxTree.ParseText(p.Value, path: p.Key));
        var imports = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.Linq;
            global using System.Threading;
            """);
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = Directory.GetFiles(runtime, "*.dll").Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("Synthetic", trees.Values.Append(imports), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return GuardCensus.Scan(compilation, trees, classes);
    }

    [Fact]
    public void Join_rejects_incomplete_library_but_reports_external_rows()
    {
        var inputs = new Dictionary<string, SyntaxTree> { ["src/A/File.cs"] = CSharpSyntaxTree.ParseText("class A {}") };
        var row = new FileRow("src/A/File.cs", "native");
        var linked = new FileRow("src/Common.cs", "unwritten");
        var classes = Join(inputs, [row, linked], "src/A", "fixture", out var outside, out _);
        Assert.Equal("native", classes[row.Path]);
        Assert.Equal(linked, Assert.Single(outside));
        Assert.Throws<InvalidDataException>(() => Join(inputs, [], "src/A", "fixture", out _, out _));
        Assert.Throws<InvalidDataException>(() => Join(inputs, [row, row], "src/A", "fixture", out _, out _));
        Assert.Throws<InvalidDataException>(() => Join(inputs, [row with { Class = "unwritten" }], "src/A", "fixture", out _, out _));
    }

    private const string Pin = "0597ddfbd4ec594d9c42edd745fe728a2198bad9";
    private const string Imports = "src/Serilog/GlobalUsings.cs";
    private const string Metadata = "src/Serilog/Properties/AssemblyInfo.cs";

    private static Dictionary<string, SyntaxTree> MetadataFixture() => new()
    {
        [Imports] = CSharpSyntaxTree.ParseText("global using System;"),
        [Metadata] = CSharpSyntaxTree.ParseText("using System.Reflection; [assembly: AssemblyTitle(\"fixture\")]")
    };

    [Fact]
    public void Only_verified_omissions_at_the_registered_pin_are_listed_without_classes()
    {
        var inputs = MetadataFixture();
        var classes = Join(inputs, [], "src/Serilog", Pin, out var outside, out var exclusions);
        Assert.Empty(classes);
        Assert.Empty(outside);
        Assert.Equal([Imports, Metadata], exclusions);
        var compilation = CSharpCompilation.Create("Fixture", inputs.Values,
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(GuardCensus.Scan(compilation, inputs, classes));
        Assert.Throws<InvalidDataException>(() => Join(inputs, [], "src/Serilog", "different", out _, out _));
        var row = new FileRow(Imports, "native");
        Assert.Single(Join(inputs, [row], "src/Serilog", Pin, out _, out exclusions));
        Assert.Equal([Metadata], exclusions);
        Assert.Throws<InvalidDataException>(() => Join(inputs, [row, row], "src/Serilog", Pin, out _, out _));
        Assert.Throws<InvalidDataException>(() => Join(inputs, [new(Metadata, "unwritten")], "src/Serilog", Pin, out _, out _));
        inputs["src/Serilog/Nested/GlobalUsings.cs"] = inputs[Imports];
        Assert.Throws<InvalidDataException>(() => Join(inputs, [], "src/Serilog", Pin, out _, out _));
    }

    [Fact]
    public void Both_metadata_originals_are_required_and_checked_even_with_rows()
    {
        FileRow[] rows = [new(Imports, "native"), new(Metadata, "native")];
        foreach (var path in new[] { Imports, Metadata })
        {
            var inputs = MetadataFixture();
            var valid = inputs[path].ToString();
            inputs.Remove(path);
            Assert.Throws<InvalidDataException>(() => Join(inputs, [], "src/Serilog", Pin, out _, out _));
            foreach (var invalid in new[] { "", "using ;", valid + "\nclass C {}",
                         valid + "\n#if NEVER\nclass Hidden {}\n#endif",
                         valid + "\nvoid F(int x) { if (x < 0) throw new Exception(); }",
                         path == Imports ? "[assembly: CLSCompliant(true)]" : "[module: CLSCompliant(true)]" })
            {
                inputs[path] = CSharpSyntaxTree.ParseText(invalid);
                Assert.Throws<InvalidDataException>(() => Join(inputs, rows, "src/Serilog", Pin, out _, out _));
            }
        }
    }
}
