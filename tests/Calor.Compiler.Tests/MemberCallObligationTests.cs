using System.Reflection;
using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification.Obligations;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

public sealed class MemberCallObligationTests
{
    private static (ModuleNode Module, ObligationTracker Tracker) Solve(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Errors));
        var tracker = new ObligationTracker();
        new ObligationGenerator(tracker).Generate(module);
        using var context = Z3ContextFactory.Create();
        using var solver = new ObligationSolver(context);
        solver.SolveAll(tracker, module);
        return (module, tracker);
    }

    private static Obligation OnlyCall(ObligationTracker tracker)
        => Assert.Single(tracker.Obligations, o => o.CalleeName != null);

    [Theory]
    [InlineData("this.Upper(1, 2)", ObligationStatus.Discharged)]
    [InlineData("Upper(2, 1)", ObligationStatus.Failed)]
    [InlineData("this.Upper(hi, lo)", ObligationStatus.Discharged)]
    [InlineData("this.Upper(lo, hi)", ObligationStatus.Failed)]
    [InlineData("this.Upper(hi: lo, lo: hi)", ObligationStatus.Discharged)]
    [InlineData("this.Upper(Get(), 1)", ObligationStatus.Unsupported)]
    public void SimultaneousSubstitution(string call, ObligationStatus expected)
    {
        var (module, tracker) = Solve($$"""
            module Test
              class Box
                func Upper private (int:lo, int:hi | (# > lo)) → int
                  return hi
                func Probe (int:lo | (# > hi), int:hi) → int
                  !
                  return {{call}}
            """);
        var site = OnlyCall(tracker);
        var caller = module.Classes[0].Methods[1];
        Assert.Equal(caller.Id, site.FunctionId);
        Assert.Equal(Assert.IsType<ReturnStatementNode>(caller.Body[0]).Expression!.Span, site.Span);
        Assert.Equal(expected, site.Status);
    }

    [Theory]
    [InlineData("long", "int:x", "x")]
    [InlineData("int", "int:x | (exists int:x where true : (# == x))", "-1")]
    public void WidthAndCaptureRefusals(string type, string caller, string argument)
    {
        var (_, tracker) = Solve($$"""
            module Test
              class Box
                func Positive private ({{type}}:v | (# > 0)) → {{type}}
                  return v
                func Probe ({{caller}}) → {{type}}
                  !
                  return this.Positive({{argument}})
            """);
        Assert.Equal(ObligationStatus.Unsupported, OnlyCall(tracker).Status);
    }

    [Fact]
    public void SourceIdentitySeparatesUnrelatedTargetsAndShortCircuitIsNotARefutation()
    {
        var (_, tracker) = Solve("""
            module Test
              class A public
                func M public static (int:x | (# > 0)) → bool
                  !
                  return true
              class B public
                func M public static (int:x | (# < 0)) → bool
                  !
                  return true
              func First private () → bool
                return A.M(1)
              func Second private () → bool
                return B.M(1)
              func Third private () → bool
                return false && B.M(1)
            """);
        Assert.Equal([ObligationStatus.Discharged, ObligationStatus.Failed, ObligationStatus.Unsupported],
            tracker.Obligations.Where(o => o.CalleeName != null).Select(o => o.Status));
    }

    [Fact]
    public void UnqualifiedStaticCallRequiresClosedContainer()
    {
        foreach (var partial in new[] { false, true })
        {
            var source = $$"""
                module Test
                  module Fees{{(partial ? " partial" : "")}}
                    func Cost (int:amount | (# > 0)) → int
                      !
                      return amount
                    func Probe (int:amount | (# > 0)) → int
                      !
                      let int:cost = Cost(amount)
                      return cost
                """;
            var options = new CompilationOptions { VerifyContracts = true, VerifyRefinements = true,
                VerificationCacheOptions = new() { Enabled = false }, StatusWriter = TextWriter.Null };
            var result = Program.Compile(source, "fees.calr", options);
            Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
            Assert.Equal(partial ? ObligationStatus.Unsupported : ObligationStatus.Discharged,
                OnlyCall(options.ObligationResults!).Status);
        }
    }

    [Fact]
    public void ExplicitReceiverUsesTheSelectedClassNotTheCallersMember()
    {
        var (_, tracker) = Solve("""
            module Test
              class A public
                func M public (int:x | (# < 0)) → int
                  !
                  return x
              class B public
                func M public (int:x | (# > 0)) → int
                  !
                  return x
                func Probe public (A:a, int:v | (# < 0)) → int
                  !
                  return a.M(v)
            """);
        Assert.Equal(ObligationStatus.Discharged, OnlyCall(tracker).Status);
    }

    [Fact]
    public void MemberRefWriteKillsCallerEntryFact()
    {
        var (_, tracker) = Solve("""
            module Test
              class Box public
                func Change private (ref int:v) → int
                  set v -1
                  return v
                func Positive private (int:v | (# > 0)) → int
                  return v
                func Probe private (int:x | (# > 0)) → int
                  let y = this.Change(ref x)
                  return this.Positive(x)
            """);
        Assert.Equal(ObligationStatus.Unsupported, OnlyCall(tracker).Status);
    }

    [Fact]
    public void ConstructorAndOperatorOwnTheirCallsAndWritesAreDistinct()
    {
        var (module, tracker) = Solve("""
            module Test
              func Check private (int:v | (# > 0)) → void
                set v 1
              class Box
                ctor (int:x)
                  Check(1)
                op + (Box:b, int:x) → int
                  !
                  Check(1)
                  return x
            """);
        var cls = module.Classes[0];
        foreach (var owner in new[] { cls.Constructors[0].Id, cls.OperatorOverloads[0].Id })
            Assert.Equal("Check", Assert.Single(tracker.GetByFunction(owner)).CalleeName);
        Assert.Null(Assert.Single(tracker.GetByFunction(module.Functions[0].Id),
            o => o.Kind == ObligationKind.Subtype).CalleeName);
    }

    [Theory]
    [InlineData("virtual", "other.M(x)")]
    [InlineData("abstract", "other.M(x)")]
    [InlineData("override", "other.M(x)")]
    [InlineData("interface", "other.M(x)")]
    [InlineData("inherited", "other.M(x)")]
    [InlineData("overload", "this.M(x)")]
    [InlineData("generic", "this.M<int>(x)")]
    [InlineData("field", "other.M(x)")]
    [InlineData("qualified", "other.M(x)")]
    [InlineData("property", "other.M(x)")]
    [InlineData("ref", "this.M(ref x)")]
    [InlineData("out", "this.M(out x)")]
    [InlineData("local", "this.M(y)")]
    [InlineData("shadow", "M(x)")]
    [InlineData("mutation", "this.M(x)")]
    public void RefusalsReachBothChannels(string shape, string call)
    {
        var prefix = shape switch
        {
            "interface" or "inherited" => "  interface I\n    func M (int:v | (# > 0)) → int\n      !\n",
            "override" => "  class Base public\n    func M public virtual (int:v | (# > 0)) → int\n      !\n      return v\n",
            _ => ""
        };
        var parent = shape switch
        {
            "interface" or "inherited" => "    implements I\n",
            "override" => "    extends Base\n",
            _ => ""
        };
        var member = shape == "property" ? "property int:limit public\n      get\n        return 5" : "field int:limit public = 5";
        var modifier = shape is "virtual" or "abstract" or "override" ? shape : "";
        var byRef = shape is "ref" or "out" ? shape + " " : "";
        var limit = shape switch { "field" or "property" => "limit", "qualified" => "this.limit", _ => "0" };
        var refinement = shape == "inherited" ? "" : $" | (# > {limit})";
        var before = shape switch
        {
            "local" => "let y = x",
            "shadow" => "let M = (int:a) => this.M(a)",
            "mutation" => "set x -1",
            _ => ""
        };
        var source = $$"""
            module Test
            {{prefix}}  class Box public {{(shape == "abstract" ? "abstract" : "")}}
            {{parent}}    {{member}}
                func M{{(shape == "generic" ? "<T>" : "")}} public {{modifier}} ({{byRef}}int:v{{refinement}}) → int
                  !{{(shape == "out" ? " mut\n      set v 1" : "")}}
                  {{(shape == "abstract" ? "" : "return v")}}
                {{(shape == "overload" ? "func M public (bool:v) → int\n      !\n      return 1" : "")}}
                func Probe public (Box:other, int:limit, int:x) → int
                  ! alloc, mut, throw
                  {{before}}
                  return {{call}}
            """;
        var options = new CompilationOptions { VerifyContracts = true, VerifyRefinements = true,
            VerificationCacheOptions = new() { Enabled = false }, StatusWriter = TextWriter.Null };
        var result = Program.Compile(source, "refusal.calr", options);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
        Assert.NotNull(options.VerificationResults);
        Assert.Equal(ObligationStatus.Unsupported, OnlyCall(options.ObligationResults!).Status);
    }

    [Theory]
    [InlineData("this.M(1)")]
    [InlineData("Checks.Static(1)")]
    [InlineData("new Box(1)")]
    public void WarmContractCacheCannotHideChangedCallOrElideEntry(string call)
    {
        var directory = Directory.CreateTempSubdirectory("member-call-");
        try
        {
            foreach (var value in new[] { 1, 1, -1, 1 })
            {
                var source = $$"""
                    module Test
                      class Checks public
                        func Static public static (int:v | (# > 0)) → int
                          !
                          return v
                      class Box public
                        field int:Value public
                        ctor public (int:v | (# > 0))
                          set Value v
                        func M private (int:v | (# > 0)) → int
                          return v
                        func Probe public () → {{(call.StartsWith("new", StringComparison.Ordinal) ? "Box" : "int")}}
                          ! alloc, mut, throw
                          return {{call.Replace("(1)", $"({value})", StringComparison.Ordinal)}}
                    """;
                var options = new CompilationOptions
                {
                    VerifyContracts = true, VerifyRefinements = true, ElideProvenGuards = true,
                    VerificationCacheOptions = new VerificationCacheOptions { Enabled = true, ProjectDirectory = directory.FullName },
                    StatusWriter = TextWriter.Null
                };
                var result = Program.Compile(source, "calls.calr", options);
                Assert.True(options.ObligationResults != null, string.Join("\n", result.Diagnostics.Errors));
                Assert.Equal(value < 0 ? ObligationStatus.Failed : ObligationStatus.Discharged,
                    OnlyCall(options.ObligationResults!).Status);
                Assert.Equal(value < 0, result.HasErrors);
                Assert.Contains("ArgumentOutOfRangeException", result.GeneratedCode);
                var compilation = CSharpCompilation.Create("Calls_" + Guid.NewGuid().ToString("N"),
                    [CSharpSyntaxTree.ParseText(GeneratedCSharpCompiler.GlobalUsingsPreamble + result.GeneratedCode)],
                    GeneratedCSharpCompiler.References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                using var stream = new MemoryStream();
                var emission = compilation.Emit(stream);
                Assert.True(emission.Success, string.Join("\n", emission.Diagnostics));
                var assembly = Assembly.Load(stream.ToArray());
                var type = assembly.GetType("Box")!;
                var box = Activator.CreateInstance(type, [1]);
                var probe = type.GetMethod("Probe")!;
                if (value < 0)
                    Assert.IsType<ArgumentOutOfRangeException>(Assert.Throws<TargetInvocationException>(
                        () => probe.Invoke(box, null)).InnerException);
                else if (call.StartsWith("new", StringComparison.Ordinal))
                    Assert.Equal(1, type.GetField("Value")!.GetValue(probe.Invoke(box, null)));
                else
                    Assert.Equal(1, probe.Invoke(box, null));
                var error = Assert.Throws<TargetInvocationException>(() => call switch
                {
                    "new Box(1)" => Activator.CreateInstance(type, [-1]),
                    "this.M(1)" => type.GetMethod("M", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(box, [-1]),
                    _ => assembly.GetType("Checks")!.GetMethod("Static")!.Invoke(null, [-1])
                });
                Assert.IsType<ArgumentOutOfRangeException>(error.InnerException);
            }
            Assert.NotEmpty(directory.EnumerateFiles("*.json", SearchOption.AllDirectories));
        }
        finally { directory.Delete(true); }
    }
}
