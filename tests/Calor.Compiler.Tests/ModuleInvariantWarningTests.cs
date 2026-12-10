using Calor.Compiler.Diagnostics;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// 0.32 window row (#1784, #1793): a module-level <c>invariant</c> is checked nowhere,
/// so every use reports Calor0303. The form still compiles.
/// </summary>
public class ModuleInvariantWarningTests
{
    [Fact]
    public void EachModuleInvariant_ReportsOneWarning_AndStillCompiles()
    {
        var result = Program.Compile("""
            module Invariants
              invariant (1 > 0)
              invariant (2 > 1)
              func Read public () → int
                !
                return 1
            """);

        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        var warnings = result.Diagnostics.Where(d => d.Code == DiagnosticCode.ModuleInvariantUnchecked).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.Equal(DiagnosticSeverity.Warning, w.Severity));
        Assert.Equal(new[] { 2, 3 }, warnings.Select(w => w.Span.Line).ToArray());
        Assert.Contains("is not checked", warnings[0].Message);
        Assert.Contains("// INVARIANT:", result.GeneratedCode);
    }

    [Fact]
    public void ModuleWithoutInvariant_ReportsNoWarning()
    {
        var result = Program.Compile("""
            module Plain
              func Read public (int:x) → int
                !
                => result == x
                return x
            """);

        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.ModuleInvariantUnchecked);
    }
}
