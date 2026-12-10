using Calor.Compiler;
using Xunit;

namespace Calor.RoundTrip.Harness.Tests;

/// <summary>
/// #1795: the strict-compile leg runs on SyntheticLib, which converts to Calor with no
/// contracts, so on that subject its contract half has nothing to observe. These canaries
/// compile fixed Calor text with exactly the options object the leg uses
/// (<see cref="RoundTripPipeline.CreateCalorCompileOptions"/> with <c>strictCompile: true</c>)
/// and with the permissive options the other legs use, and pin what differs.
/// </summary>
public class StrictCompileCanaryTests
{
    private static CompilationResult Compile(string source, bool strict)
        => Calor.Compiler.Program.Compile(source, "canary.calr", RoundTripPipeline.CreateCalorCompileOptions(strict));

    [Fact]
    public void PureFunctionWritingToTheConsole_FailsOnlyUnderTheStrictOptions()
    {
        const string source = """
            module Canary
              func Greet public () → void
                !
                System.Console.WriteLine("hello")
            """;

        var strict = Compile(source, strict: true);
        Assert.True(strict.HasErrors);
        Assert.Contains(strict.Diagnostics.Errors, error => error.Code.StartsWith("Calor04", StringComparison.Ordinal));

        var permissive = Compile(source, strict: false);
        Assert.False(permissive.HasErrors, string.Join(Environment.NewLine, permissive.Diagnostics.Errors));
    }

    [Fact]
    public void Postcondition_IsCheckedOnlyUnderTheStrictOptions()
    {
        const string source = """
            module Canary
              func Next public (int:x) → int
                !
                => result >= 1
                return x + 1
            """;

        var strict = Compile(source, strict: true);
        Assert.False(strict.HasErrors, string.Join(Environment.NewLine, strict.Diagnostics.Errors));
        Assert.Contains("Calor.Runtime.ContractKind.Ensures", strict.GeneratedCode);

        var permissive = Compile(source, strict: false);
        Assert.False(permissive.HasErrors, string.Join(Environment.NewLine, permissive.Diagnostics.Errors));
        Assert.DoesNotContain("ContractKind.Ensures", permissive.GeneratedCode);
    }

    [Fact]
    public void InheritedRefinement_ThrowsArgumentOutOfRangeException()
    {
        const string source = """
            module Canary
              interface IService
                func Use (int:x | (# > 0)) → int
                  !
              class Service public
                implements IService
                func Use public (int:value) → int
                  !
                  return value
            """;
        const string guard = "throw new ArgumentOutOfRangeException(nameof(value), "
            + "\"Violation of inline refinement for parameter 'value' inherited from IService.Use\");";

        var strict = Compile(source, strict: true);
        Assert.False(strict.HasErrors, string.Join(Environment.NewLine, strict.Diagnostics.Errors));
        Assert.Contains(guard, strict.GeneratedCode);
        Assert.DoesNotContain("ContractViolationException", strict.GeneratedCode);

        // #1735: like a direct refinement, the inherited one is checked with contracts off too.
        var permissive = Compile(source, strict: false);
        Assert.False(permissive.HasErrors, string.Join(Environment.NewLine, permissive.Diagnostics.Errors));
        Assert.Contains(guard, permissive.GeneratedCode);
    }
}
