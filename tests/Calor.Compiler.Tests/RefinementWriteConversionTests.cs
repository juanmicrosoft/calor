using System.Reflection;
using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification.Obligations;
using Calor.Compiler.Verification.Z3;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// A refined variable's predicate is checked on the value it stores, so an obligation must judge
/// the assigned value after its conversion to the variable's type, not at the value's own width.
/// </summary>
public sealed class RefinementWriteConversionTests
{
    private const string Shift = "((# << 32) == #)";

    // Each write stores a value that violates the refinement, though the unconverted value meets it.
    [Theory]
    [InlineData("long:i | " + Shift, "set i 1", "0L")]
    [InlineData("long:i | " + Shift + ", int:j | (# == 1)", "set i j", "0L, 1")]
    [InlineData("long:i | " + Shift + ", int:j", "set (i, j) (1, 0)", "0L, 0")]
    [InlineData("ulong:i | " + Shift, "set i 1", "0UL")]
    [InlineData("long:i | (# * 65536 * 65536 == 0)", "set i 1", "0L")]
    [InlineData("long:i | " + Shift + ", bool:b", "if b\n  set i 1", "0L, true")]
    public void AConvertedValueThatViolatesTheRefinementIsNotProved(string parameters, string write, string arguments)
    {
        var source = Function(parameters, write);
        Assert.DoesNotContain(WriteStatuses(source), status => status == ObligationStatus.Discharged);
        Assert.IsType<ArgumentOutOfRangeException>(Run(source, arguments));
    }

    // Named refinements, compound assignments and increments have no surface syntax, but converted
    // and programmatic trees contain them. Each value here is stored in a narrower or wider type
    // whose predicate differs from the predicate on the unconverted value.
    [Theory]
    [InlineData("compound", "byte", "# > 0")]
    [InlineData("increment", "byte", "# > 0")]
    [InlineData("bind", "long", Shift)]
    [InlineData("bind", "double", "(# / 2) * 2 != #")]
    [InlineData("rebind", "long", Shift)]
    [InlineData("nested", "long", Shift)]
    public void AConversionInAProgrammaticWriteIsNotIgnored(string shape, string type, string predicate)
    {
        var module = Parse($"module P\n  func F public ({(type == "double" ? "int" : type)}:i | ({predicate})) → void\n    !\n    set i i\n");
        var span = module.Span;
        var function = module.Functions[0];
        var value = function.Parameters[0].InlineRefinement!.Predicate;
        var read = new ReferenceNode(span, "i");
        BindStatementNode Bind(string refinement, int literal, bool mutable)
            => new(span, "x", refinement, mutable, new IntLiteralNode(span, literal), new AttributeCollection());
        StatementNode[] body = shape switch
        {
            "compound" => [new CompoundAssignmentStatementNode(span, read, CompoundAssignmentOperator.Add, new IntLiteralNode(span, 1))],
            "increment" => [new ExpressionStatementNode(span, new UnaryOperationNode(span, UnaryOperator.PostIncrement, read))],
            "bind" => [Bind("T", type == "double" ? 3 : 1, false)],
            "rebind" => [Bind("T", 0, true), new AssignmentStatementNode(span, new ReferenceNode(span, "x"), new IntLiteralNode(span, 1))],
            _ => [Bind("U", 1, false)]
        };
        module = module.With(update =>
        {
            update.RefinementTypes =
            [
                new RefinementTypeNode(span, "r1", "T", type, value, new AttributeCollection()),
                new RefinementTypeNode(span, "r2", "U", "T", new BinaryOperationNode(span, BinaryOperator.GreaterOrEqual,
                    new SelfRefNode(span), new IntLiteralNode(span, 0)), new AttributeCollection())
            ];
            update.Functions = [WithBody(function, body)];
        });
        Assert.NotEqual(ObligationStatus.Discharged, Solve(module).Last(o => o.Kind == ObligationKind.Subtype).Status);
    }

    // The walk is by name, so a name with two types has no certain type and keeps its guard.
    [Fact]
    public void ANameWithTwoDeclaredTypesIsNotProved()
    {
        var module = Parse("module P\n  func F public (int:i | (# > 0)) → void\n    !\n    set i 1\n");
        var span = module.Span;
        var function = module.Functions[0];
        module = module.With(update => update.Functions = [WithBody(function,
            [.. function.Body, new BindStatementNode(span, "i", "long", true, new IntLiteralNode(span, 1), new AttributeCollection())])]);
        Assert.Equal(ObligationStatus.Unsupported, Solve(module).Single(o => o.Kind == ObligationKind.Subtype).Status);
    }

    [Fact]
    public void AViolatingWriteIsRefutedWithoutNamingTheVerifiersOwnVariable()
    {
        var obligation = Verify(Function("long:i | (# > 0)", "set i -1"), out _).ObligationResults!.Obligations
            .Single(o => o.Kind == ObligationKind.Subtype);
        Assert.Equal(ObligationStatus.Failed, obligation.Status);
        Assert.DoesNotContain("stored", obligation.CounterexampleDescription ?? "");
    }

    // The conversion is modeled, so a write that is really safe keeps its proof.
    [Theory]
    [InlineData("long:i | (# >= 0)", "set i 5")]
    [InlineData("long:i | (# >= 0), int:j | (# >= 0)", "set i j")]
    [InlineData("long:i | (# >= -2147483648), int:j", "set i j")]
    [InlineData("long:i | (# <= 4294967295), uint:j", "set i j")]
    [InlineData("uint:i | (# <= 7)", "set i 7")]
    [InlineData("ulong:i | (# <= 7)", "set i 7")]
    [InlineData("byte:i | (# > 3)", "set i 200")]
    [InlineData("sbyte:i | (# < 0)", "set i -5")]
    [InlineData("long:i | ((# << 32) != #)", "set i 1")]
    [InlineData("int:i | (# >= 0), int:j | (# >= 0)", "set i j")]
    [InlineData("int:i | (# != 5)", "set i 4")]
    [InlineData("long:i | (# >= 0), int:j | (# >= 0), int:k", "set (i, k) (j, 0)")]
    public void ASafeConvertedWriteIsProved(string parameters, string write)
        => Assert.All(WriteStatuses(Function(parameters, write)), status => Assert.Equal(ObligationStatus.Discharged, status));

    // The verifier's own variable for the stored value must not be reachable from source.
    [Fact]
    public void ASourceNameCannotReadOrCaptureTheStoredValue()
    {
        Assert.DoesNotContain(ObligationStatus.Discharged, WriteStatuses("""
            module P
              class C
                field long:__calor_stored_0 private = 0
                func F public (long:i | (# == __calor_stored_0)) → void
                  !
                  set i 1
            """));
        Assert.Equal([ObligationStatus.Discharged], WriteStatuses(Function(
            "byte:i | (exists int:__calor_stored_0 in 0..2 : (# == __calor_stored_0))", "set i 1")));
    }

    private static string Function(string parameters, string write)
        => $"module P\n  func F public ({parameters}) → void\n    !\n    {write.Replace("\n", "\n    ")}\n";

    private static ObligationStatus[] WriteStatuses(string source)
    {
        var options = Verify(source, out _);
        var statuses = options.ObligationResults!.Obligations
            .Where(obligation => obligation.Kind == ObligationKind.Subtype)
            .Select(obligation => obligation.Status).ToArray();
        Assert.NotEmpty(statuses);
        return statuses;
    }

    private static FunctionNode WithBody(FunctionNode function, IReadOnlyList<StatementNode> body)
        => new(function.Span, function.Id, function.Name, function.Visibility, function.Parameters,
            function.Output, function.Effects, body, function.Attributes);

    private static ModuleNode Parse(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAll(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("; ", diagnostics.Select(d => d.Message)));
        return module;
    }

    private static IReadOnlyList<Obligation> Solve(ModuleNode module)
    {
        var tracker = new ObligationTracker();
        new ObligationGenerator(tracker).Generate(module);
        using var solver = new ObligationSolver(Z3ContextFactory.Create());
        solver.SolveAll(tracker, module);
        return tracker.Obligations;
    }

    private static CompilationOptions Verify(string source, out CompilationResult result, bool verify = true)
    {
        var options = new CompilationOptions
        {
            VerifyRefinements = verify,
            ElideProvenGuards = true,
            StatusWriter = TextWriter.Null
        };
        result = Program.Compile(source, "write-conversion.calr", options);
        Assert.True(!verify || options.ObligationResults != null, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return options;
    }

    // Runs the program with every guard kept (a refuted write is a compile error) and returns
    // what it throws.
    private static Exception? Run(string source, string arguments)
    {
        Verify(source, out var result, verify: false);
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var entry = "using static GlobalModule; public static class Entry { public static void Run() => F(" + arguments + "); }";
        var compilation = CSharpCompilation.Create(
            $"WriteConversion_{Guid.NewGuid():N}",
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
