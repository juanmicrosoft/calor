using System.Reflection;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Obligations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #2262: a tuple target writes each of its elements. Facts about an element must not survive
/// the write, and a refined element is checked like a plain write.
/// </summary>
public sealed class TupleWriteObligationTests
{
    private const string Swap = "set (i, j) (j, i)";

    // Every obligation here is false at run time for some input, so none may be discharged.
    [Theory]
    [InlineData("int:i, int:j", "if i >= 0\n  " + Swap + "\n  proof i >= 0")]
    [InlineData("int:i, int:j, int:k", "if i >= 0\n  set ((i, j), k) ((j, i), k)\n  proof i >= 0")]
    [InlineData("int:i, int:n, int:j", "if i < n\n  set (n, j) (j, n)\n  proof i < n")]
    [InlineData("int:i, int:j", "while i >= 0\n  " + Swap + "\n  proof i >= 0\n  return i")]
    [InlineData("int:i, int:j", "if i < 0\n  throw new ArgumentException()\n" + Swap + "\nproof i >= 0")]
    [InlineData("int:i | (# >= 0), int:j", Swap + "\nproof i >= 0")]
    [InlineData("int:i, int:j | (i >= 0)", Swap + "\nproof i >= 0")]
    [InlineData("int:i | (# >= 0), int:j", Swap + "\nlet int:k = i\nproof k >= 0")]
    [InlineData("int:i, int:j", "if i >= 0 && i < 100\n  " + Swap + "\n  proof i + 1 > 0")]
    public void FactsAboutATupleElementDoNotSurviveTheWrite(string parameters, string body)
        => Assert.Equal(ObligationStatus.Unsupported, ProofStatus(parameters, body));

    [Fact]
    public void AStringGuardDoesNotSurviveATupleWrite()
        => Assert.Equal(
            ObligationStatus.Unsupported,
            ProofStatus("string:s, string:t, int:i", "if s == \"a\"\n  set (s, t) (t, s)\n  proof s == \"a\""));

    [Fact]
    public void ACallArgumentIsNotProvedFromAFactTheTupleWriteEnded()
    {
        var options = Verify("""
            module P
              func Need public (int:x | (# >= 0)) → int
                !
                return x
              func F public (int:i | (# >= 0), int:j) → int
                !
                set (i, j) (j, i)
                return Need(i)
            """, out _);
        Assert.DoesNotContain(
            options.ObligationResults!.Obligations,
            obligation => obligation.Kind == ObligationKind.Subtype
                && obligation.Status == ObligationStatus.Discharged);
    }

    [Fact]
    public void FactsAboutOtherVariablesSurviveATupleWrite()
        => Assert.Equal(
            ObligationStatus.Discharged,
            ProofStatus("int:i, int:j, int:k", "if k >= 0\n  " + Swap + "\n  proof k >= 0"));

    [Theory]
    [InlineData("int:i | (# >= 0), int:j", Swap, false)]
    [InlineData("int:i | (# >= 0), int:j", Swap, true)]
    [InlineData("int:i | (# >= 0), int:j, int:k", "set (k, (i, j)) (0, (j, i))", true)]
    [InlineData("int:i | (# >= 0), int:j", "set (i, j) Pair(j, i)", true)]
    public void ARefinedTupleElementIsCheckedAtRunTime(string parameters, string body, bool verify)
    {
        var source = Function(parameters, body);
        var method = Load(source, verify).GetTypes().Single(type => type.GetMethod("F") != null).GetMethod("F")!;
        object[] Arguments(int j) => method.GetParameters().Length == 3 ? [1, j, 0] : [1, j];

        Assert.Equal(7, method.Invoke(null, Arguments(7)));
        var failure = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, Arguments(-5)));
        Assert.IsType<ArgumentOutOfRangeException>(failure.InnerException);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARefinementOverAnotherElementReadsItsNewValue(bool elide)
    {
        // i receives the old j and j becomes 10: `j >= j` holds before the write, 1 >= 10 does not after.
        var method = Load(
            Function("int:j, int:i | (# >= j)", "set (i, j) (j, 10)"), verify: true, elide)
            .GetTypes().Single(type => type.GetMethod("F") != null).GetMethod("F")!;
        Assert.Equal(10, method.Invoke(null, [10, 10]));
        var failure = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, [1, 1]));
        Assert.IsType<ArgumentOutOfRangeException>(failure.InnerException);
    }

    [Fact]
    public void AliasedReferenceParametersKeepTheirStoreOrder()
    {
        var type = Load("""
            module P
              func F public (ref int:i | (# >= 0), ref int:j, int:v) → int
                ! alloc, throw, mut
                set (i, j) (v, 2)
                return j
              func Alias public (int:v) → int
                ! alloc, throw, mut
                var int:x = 3
                return F(ref x, ref x, v)
            """, verify: false).GetTypes().Single(candidate => candidate.GetMethod("Alias") != null);
        Assert.Equal(2, type.GetMethod("Alias")!.Invoke(null, [1]));
    }

    // The value paired with i satisfies its refinement, but a later store to the same storage
    // (directly, or through the bound k) breaks it, so the check must not be elided.
    [Theory]
    [InlineData("ref int:i | (# >= 0), ref int:j", "set (i, j) (5, -5)", "ref x, ref x")]
    [InlineData("ref int:k, ref int:j, int:i | (# >= k)", "set (i, j) (k, 10)", "ref x, ref x, 3")]
    public void AnAliasedStoreCannotElideTheCheck(string parameters, string body, string arguments)
    {
        var type = Load($$"""
            module P
              func F public ({{parameters}}) → int
                ! alloc, throw, mut
                {{body}}
                return i
              func Alias public () → int
                ! alloc, throw, mut
                var int:x = 3
                return F({{arguments}})
            """, verify: true).GetTypes().Single(candidate => candidate.GetMethod("Alias") != null);
        var failure = Assert.Throws<TargetInvocationException>(
            () => type.GetMethod("Alias")!.Invoke(null, null));
        Assert.IsType<ArgumentOutOfRangeException>(failure.InnerException);
    }

    [Fact]
    public void AParameterNamedLikeAGeneratedTemporaryStillCompiles()
        => Load(
            Function(
                "int:i | (# >= 0), int:__refinementCandidate0",
                "set (i, __refinementCandidate0) (__refinementCandidate0, i)"),
            verify: true);

    [Fact]
    public void ATupleWriteOfAProvedValueIsDischarged_AndAWrongOneIsNot()
    {
        ObligationStatus Write(string value) => Assert.Single(
            Verify(Function("int:i | (# >= 0), int:j", $"set (i, j) ({value}, 0)"), out _)
                .ObligationResults!.Obligations,
            obligation => obligation.Kind == ObligationKind.Subtype).Status;

        Assert.Equal(ObligationStatus.Discharged, Write("5"));
        Assert.NotEqual(ObligationStatus.Discharged, Write("-5"));
    }

    private static string Function(string parameters, string body) => $$"""
        module P
          func Pair public (int:a, int:b) → (int, int)
            !
            return (a, b)
          func F public ({{parameters}}) → int
            ! alloc, throw
            {{body.Replace("\n", "\n    ", StringComparison.Ordinal)}}
            return {{(parameters.Contains("int:i", StringComparison.Ordinal) ? "i" : "0")}}
        """;

    private static ObligationStatus ProofStatus(string parameters, string body)
        => Assert.Single(
            Verify(Function(parameters, body), out _).ObligationResults!.Obligations,
            obligation => obligation.Kind == ObligationKind.ProofObligation).Status;

    // The guard reads the variable once, after both stores, so the first value is never checked.
    [Theory]
    [InlineData("int:i | (# != 1)")]
    [InlineData("long:i | ((# << 32) == #)")]
    public void AnOverwrittenElementIsNotRefuted(string parameter)
    {
        var options = Verify($"module P\n  func F public ({parameter}) → void\n    !\n    set (i, i) (1, 0)\n", out var result);
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.All(options.ObligationResults!.Obligations.Where(o => o.Kind == ObligationKind.Subtype),
            obligation => Assert.Equal(ObligationStatus.Unsupported, obligation.Status));
    }

    private static CompilationOptions Verify(string source, out CompilationResult result, bool verify = true, bool elide = true)
    {
        var options = new CompilationOptions
        {
            VerifyRefinements = verify,
            ElideProvenGuards = elide,
            StatusWriter = TextWriter.Null
        };
        result = Program.Compile(source, "tuple-write.calr", options);
        return options;
    }

    private static Assembly Load(string source, bool verify, bool elide = true)
    {
        Verify(source, out var result, verify, elide);
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var compilation = CSharpCompilation.Create(
            $"TupleWrite_{Guid.NewGuid():N}",
            [CSharpSyntaxTree.ParseText(GeneratedCSharpCompiler.GlobalUsingsPreamble + result.GeneratedCode)],
            GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join("; ", emitted.Diagnostics) + result.GeneratedCode);
        return Assembly.Load(stream.ToArray());
    }
}
