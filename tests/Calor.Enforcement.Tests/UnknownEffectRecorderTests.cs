using Calor.Compiler;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Xunit;

namespace Calor.Enforcement.Tests;

/// <summary>
/// #1802 part 1: the opt-in record of how much of a module is outside effect checking
/// because of <c>unknown</c>, read through <see cref="CompilationOptions.UnknownEffects"/>.
/// </summary>
public sealed class UnknownEffectRecorderTests
{
    // System.Version's constructors have no effect contract
    // (NativeEffectSuggestionTests.UnknownConstructorEffects_RemainErrorsWithoutAnInventedDeclaration).
    private const string Source = """
        module Probe
          func Make public () → int
            ! unknown
            let System.Version:first = new System.Version()
            let System.Version:second = new System.Version()
            return 0
          func Pure public (int:value) → int
            !
            return System.Math.Abs(value)

        """;

    [Fact]
    public void UnknownDeclaredCallable_RecordsTwoUnknownChargedSites_WithoutCalor0411()
    {
        var recorder = new UnknownEffectRecorder();
        var result = Program.Compile(Source, "probe.calr", new CompilationOptions { UnknownEffects = recorder });

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.UnknownExternalCall);
        var record = Assert.IsType<UnknownEffectRecord>(recorder.Record);
        var declared = Assert.Single(record.Callables, callable => callable.DeclaresUnknown);
        Assert.Equal("Make", declared.Name);
        Assert.False(Assert.Single(record.Callables, callable => callable.Name == "Pure").DeclaresUnknown);
        Assert.Equal(1, record.DeclaresUnknownCount);
        Assert.Equal(2, record.ChargedUnknownSiteCount);
        Assert.All(record.Sites.Where(site => site.ChargedUnknown), site =>
        {
            Assert.Equal("constructor", site.Kind);
            Assert.Equal("System.Version..ctor", Assert.Single(site.Callees));
        });
        // Math.Abs has a contract: a looked-up site that is not charged unknown.
        Assert.Contains(record.Sites, site => site.LookedUp && !site.ChargedUnknown);

        var json = record.ToJson();
        Assert.Equal(2, (int)json["sites"]!["charged_unknown"]!);
        Assert.Equal("System.Version..ctor", (string)json["unknown_callees"]![0]!["callee"]!);
        Assert.Equal(2, (int)json["unknown_callees"]![0]!["sites"]!);
        Assert.Contains(json["callable_list"]!.AsArray(), callable =>
            (string)callable!["name"]! == "Make" && (bool)callable["declares_unknown"]!);
    }

    [Fact]
    public void Recording_DoesNotChangeDiagnosticsOrGeneratedCode()
    {
        var source = Source.Replace("    ! unknown\n", "    ! alloc\n", StringComparison.Ordinal);
        var plain = Program.Compile(source, "probe.calr");
        var recorder = new UnknownEffectRecorder();
        var recorded = Program.Compile(source, "probe.calr", new CompilationOptions { UnknownEffects = recorder });

        Assert.Equal(plain.GeneratedCode, recorded.GeneratedCode);
        Assert.Equal(plain.Diagnostics.Select(d => (d.Code, d.Span, d.Message)),
            recorded.Diagnostics.Select(d => (d.Code, d.Span, d.Message)));
        Assert.Contains(plain.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.UnknownExternalCall);
        Assert.Equal(2, recorder.Record!.ChargedUnknownSiteCount);
    }

    [Fact]
    public void EffectPassNotRun_LeavesNoRecord()
    {
        var recorder = new UnknownEffectRecorder();
        Program.Compile(Source, "probe.calr",
            new CompilationOptions { UnknownEffects = recorder, EnforceEffects = false });
        Assert.Null(recorder.Record);
    }
}
