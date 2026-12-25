using System.Reflection;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Obligations;
using Calor.Compiler.Verification.Z3;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// In C# <c>x / 0</c>, <c>x % 0</c> and <c>MinValue / -1</c> throw; the solver gives each of
/// them a value. A check that would throw must not be discharged, and a state that throws is
/// not a counterexample.
/// </summary>
public sealed class ObligationDivisionTests
{
    // The guard itself throws on the stored value, so the write must not lose it.
    [Theory]
    [InlineData("int:i | (# % # == 0)", "set i 0", "1", typeof(DivideByZeroException))]
    [InlineData("int:i | (# / # <= 1)", "set i 0", "1", typeof(DivideByZeroException))]
    [InlineData("uint:i | (# % # == 0u)", "set i 0u", "1u", typeof(DivideByZeroException))]
    [InlineData("int:i | (# / -1 == #)", "set i (-2147483647 - 1)", "0", typeof(OverflowException))]
    [InlineData("long:i | (# / -1L == #)", "set i (-9223372036854775807L - 1L)", "0L", typeof(OverflowException))]
    [InlineData("int:i | (# % -1 == 0)", "set i (-2147483647 - 1)", "1", typeof(OverflowException))]
    public void AWriteWhoseCheckThrowsIsNotDischarged(string parameter, string write, string argument, Type thrown)
    {
        var source = Function(parameter, write);
        Assert.All(new[] { true, false }, overflowChecked =>
            Assert.Equal(ProofStatus.Unsupported, WriteStatus(source, overflowChecked)));
        // The entry check divides by the argument, which may throw the same exception.
        Assert.IsType(thrown, Run(source, argument));
    }

    // Some stored values pass and others make the check throw: the proof is conditional.
    [Theory]
    [InlineData("int:i | (# % # == 0), int:j", "set i j")]
    [InlineData("int:i | (# / -1 == 0 - #), int:j", "set i j")]
    [InlineData("int:i | (# >= 0), int:j | (# >= 0)", "set i (1 / j)")]
    [InlineData("int:i | (# >= 0), int:j | (# >= 0)", "set i (1 % j)")]
    public void AWriteThatMayThrowIsConditional(string parameters, string write)
    {
        foreach (var overflowChecked in new[] { true, false })
        {
            var obligation = Write(Function(parameters, write), overflowChecked);
            Assert.Equal(ProofStatus.Assumed, obligation.Outcome!.Status);
            Assert.Contains(Z3Verifier.ObligationDivisionAssumption, obligation.Outcome.Assumptions);
            Assert.NotEqual(ObligationStatus.Discharged, obligation.Status);
        }
    }

    // The divisor is known, or short-circuiting keeps the division from running.
    [Theory]
    [InlineData("int:i | (# / 2 <= 5)", "set i 10")]
    [InlineData("int:i | (100 / # == 20)", "set i 5")]
    [InlineData("int:i | (# == 0 || 10 % # <= 10), int:j", "set i j")]
    [InlineData("int:i | (# != 0 && 10 / # >= 1)", "set i 5")]
    [InlineData("int:i | (# >= 0), int:j | (# > 0)", "set i (10 / j)")]
    public void ADivisionThatCannotThrowIsStillDischarged(string parameters, string write)
        => Assert.All(new[] { true, false }, overflowChecked =>
            Assert.Equal(ProofStatus.Proven, WriteStatus(Function(parameters, write), overflowChecked)));

    [Theory]
    [InlineData("int:i | (# < 5), int:j | (# > 0)", "set i (10 / j)")]
    public void AWrongValueIsStillRefuted(string parameters, string write)
        => Assert.All(new[] { true, false }, overflowChecked =>
            Assert.Equal(ProofStatus.Refuted, WriteStatus(Function(parameters, write), overflowChecked)));

    [Theory]
    [InlineData("int:i", "proof i % i == 0", ProofStatus.Assumed)]
    [InlineData("int:i", "if i > 0\n  proof i % i == 0", ProofStatus.Proven)]
    [InlineData("int:i", "let int:k = i % i\nproof k == 0", ProofStatus.Assumed)]
    // The condition divided by j and completed, so j is not zero.
    [InlineData("int:j", "if 10 / j <= 10\n  proof j != 0", ProofStatus.Proven)]
    [InlineData("int:j", "if j == 0 || 10 / j <= 10\n  proof j != 0", ProofStatus.Unsupported)]
    public void AProofStatementFollowsTheSameRule(string parameter, string body, ProofStatus expected)
    {
        foreach (var overflowChecked in new[] { true, false })
        {
            var proof = Solve(Function(parameter, body), overflowChecked)
                .Single(obligation => obligation.Kind == ObligationKind.ProofObligation);
            Assert.Equal(expected, proof.Outcome!.Status);
        }
    }

    // `exists` stops at the first match, so its other elements were never divided. Assuming that
    // they completed would give j == 5 here.
    [Theory]
    [InlineData("int:j", "if (exists int:k where true : (k == 5 || 10 / (k - j) > 0))\n  proof j == 5")]
    [InlineData("int:j | (exists int:k where true : (k == 5 || 10 / (k - #) > 0))", "proof j == 5")]
    public void AnAssumedQuantifierDoesNotProveItsDivisionsCompleted(string parameter, string body)
        => Assert.Equal(ProofStatus.Unsupported, Solve(Function(parameter, body), overflowChecked: true)
            .Single(obligation => obligation.Kind == ObligationKind.ProofObligation).Outcome!.Status);

    // The value throws before the check runs, so removing a check that then always passes loses nothing.
    [Fact]
    public void AValueThatThrowsBeforeItsCheckStillThrows()
    {
        var source = Function("bool:skip | (# == true), int:i | (skip || # > 0), int:d", "set i (1 / d)");
        Assert.Equal(ProofStatus.Proven, WriteStatus(source, overflowChecked: true));
        Assert.IsType<DivideByZeroException>(Run(source, "true, 1, 0", verify: true));
    }

    [Fact]
    public void ACallArgumentWhoseCheckThrowsIsNotDischarged()
    {
        var obligation = Solve("""
            module P
              func Need public (int:x | (# % # == 0)) → int
                !
                return x
              func F public () → int
                !
                return Need(0)
            """, overflowChecked: true).Single(candidate => candidate.Kind == ObligationKind.Subtype);
        Assert.NotEqual(ObligationStatus.Discharged, obligation.Status);
    }

    [Fact]
    public void TheGuardStaysInTheCompiledProgram()
    {
        var source = Function("int:i | (# % # == 0)", "set i 0");
        Assert.IsType<DivideByZeroException>(Run(source, "1", verify: true));
    }

    private static string Function(string parameters, string body)
        => $"module P\n  func F public ({parameters}) → void\n    !\n    {body.Replace("\n", "\n    ")}\n";

    private static Obligation Write(string source, bool overflowChecked)
        => Solve(source, overflowChecked).Single(obligation => obligation.Kind == ObligationKind.Subtype);

    private static ProofStatus WriteStatus(string source, bool overflowChecked)
        => Write(source, overflowChecked).Outcome!.Status;

    private static IReadOnlyList<Obligation> Solve(string source, bool overflowChecked)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAll(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Select(d => d.Message)));
        var tracker = new ObligationTracker();
        new ObligationGenerator(tracker).Generate(module);
        if (!overflowChecked)
            module.Attributes.Add("overflow", "unchecked");
        Assert.Equal(overflowChecked, module.ShouldCheckIntegerOverflow());
        using var solver = new ObligationSolver(Z3ContextFactory.Create());
        solver.SolveAll(tracker, module);
        return tracker.Obligations;
    }

    private static Exception? Run(string source, string arguments, bool verify = false)
    {
        var result = Program.Compile(source, "obligation-division.calr", new CompilationOptions
        {
            VerifyRefinements = verify,
            ElideProvenGuards = true,
            StatusWriter = TextWriter.Null
        });
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var entry = "using static GlobalModule; public static class Entry { public static void Run() => F(" + arguments + "); }";
        var compilation = CSharpCompilation.Create(
            $"ObligationDivision_{Guid.NewGuid():N}",
            [CSharpSyntaxTree.ParseText(GeneratedCSharpCompiler.GlobalUsingsPreamble + result.GeneratedCode),
             CSharpSyntaxTree.ParseText(entry)],
            GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join("; ", emitted.Diagnostics) + result.GeneratedCode);
        var run = Assembly.Load(stream.ToArray()).GetType("Entry")!.GetMethod("Run")!;
        return Record.Exception(() => run.Invoke(null, null)) is TargetInvocationException e ? e.InnerException : null;
    }
}
