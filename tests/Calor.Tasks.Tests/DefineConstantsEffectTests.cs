using Microsoft.Build.Utilities;
using Xunit;

namespace Calor.Tasks.Tests;

/// <summary>
/// #1647: an MSBuild build states its preprocessor configuration through
/// <c>DefineConstants</c>, and the effect pass binds source calls in that one
/// configuration. Without it the pass binds every configuration and fails beyond
/// eight condition symbols. The stated configuration is checked, not waived.
/// </summary>
[Xunit.Collection(ProcessStateCollection.Name)]
public sealed class DefineConstantsEffectTests : IDisposable
{
    private readonly string _tempDir;

    // Nine condition symbols; the operator prints only when A is defined.
    private const string Source = """
        module StatedConfiguration StatedConfiguration
          class Box
            pp A
              op explicit (Box:value) → int
                ! cw
                System.Console.WriteLine("A")
                return 7
            pp else
              op explicit (Box:value) → int
                !
                return 8
          class Calls
            pp A || B || C || D || E || F || G || H || I || !A
              func Run public static (Box:value) → int
                !
                return (int)value

        """;

    public DefineConstantsEffectTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "calor-define-constants-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private TestBuildEngine Build(string defineConstants)
    {
        var project = Path.Combine(_tempDir, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(project);
        var source = Path.Combine(project, "Stated.calr");
        File.WriteAllText(source, Source);
        var engine = new TestBuildEngine();
        new CompileCalor
        {
            BuildEngine = engine,
            SourceFiles = [new TaskItem(source)],
            OutputDirectory = Path.Combine(project, "obj"),
            ProjectDirectory = project,
            ImplicitUsings = "enable",
            DefineConstants = defineConstants
        }.Execute();
        return engine;
    }

    [Fact]
    public void StatedConfiguration_IsBound_BeyondTheExhaustiveBound()
    {
        var withoutA = Build("TRACE;DEBUG;NET10_0;B");
        Assert.Empty(withoutA.Errors);

        var withA = Build("TRACE;A");
        Assert.Contains("Calor0410", withA.ErrorCodes);
        Assert.Contains(withA.Errors, error => error.Contains("cw", StringComparison.Ordinal));
        Assert.DoesNotContain(withA.Errors, error =>
            error.Contains("preprocessor condition symbols", StringComparison.Ordinal));
    }
}
