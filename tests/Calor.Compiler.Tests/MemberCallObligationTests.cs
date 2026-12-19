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

    private static string IntegerCall(string type, string caller, string argument, string predicate, bool member,
        string mode = "checked")
    {
        var container = member ? "  class Box public\n" : "";
        var indent = member ? "    " : "  ";
        return $"""
            module Test overflow {mode}
            {container}{indent}func M private ({type}:v | ({predicate})) → bool
            {indent}  return true
            {indent}func Probe public ({caller}) → bool
            {indent}  !
            {indent}  return {(member ? "this." : "")}M({argument})
            """;
    }

    [Theory]
    [InlineData("sbyte", sbyte.MinValue)]
    [InlineData("byte", byte.MaxValue)]
    [InlineData("short", short.MinValue)]
    [InlineData("ushort", ushort.MaxValue)]
    [InlineData("int", int.MinValue)]
    [InlineData("uint", uint.MaxValue)]
    [InlineData("long", long.MinValue)]
    [InlineData("ulong", ulong.MaxValue)]
    public void ExactIntegerCallsMatchRuntimeWithWarmCache(string type, object edge)
    {
        var directory = Directory.CreateTempSubdirectory("integer-call-");
        try
        {
            var predicate = edge is byte or ushort or uint or ulong ? "# < 1" : "# > 0";
            foreach (var constrained in new[] { true, true, false })
            {
                var caller = constrained ? $"{type}:x | ({predicate})" : $"{type}:x";
                var expected = constrained ? ObligationStatus.Discharged : ObligationStatus.Failed;
                Assert.Equal(expected, OnlyCall(Solve(IntegerCall(type, caller, "x", predicate, false)).Tracker).Status);
                var source = IntegerCall(type, caller, "x", predicate, true);
                var options = new CompilationOptions
                {
                    VerifyContracts = true, VerifyRefinements = true, ElideProvenGuards = true,
                    VerificationCacheOptions = new() { Enabled = true, ProjectDirectory = directory.FullName },
                    StatusWriter = TextWriter.Null
                };
                var result = Program.Compile(source, "integer.calr", options);
                Assert.True(options.ObligationResults != null, string.Join("\n", result.Diagnostics.Errors));
                var call = OnlyCall(options.ObligationResults);
                Assert.Equal(expected, call.Status);
                Assert.False(call.Outcome!.IsVacuous);
                Assert.Equal(!constrained, result.HasErrors);
                var box = CompileBox(result.GeneratedCode);
                var instance = Activator.CreateInstance(box);
                var callee = box.GetMethod("M", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.IsType<ArgumentOutOfRangeException>(Assert.Throws<TargetInvocationException>(
                    () => callee.Invoke(instance, [edge])).InnerException);
                var probe = box.GetMethod("Probe")!;
                var valid = Convert.ChangeType(predicate == "# < 1" ? 0 : 1, edge.GetType());
                Assert.Equal(true, probe.Invoke(instance, [valid]));
                if (!constrained)
                    Assert.IsType<ArgumentOutOfRangeException>(Assert.Throws<TargetInvocationException>(
                        () => probe.Invoke(instance, [edge])).InnerException);
            }
            Assert.NotEmpty(directory.EnumerateFiles("*.json", SearchOption.AllDirectories));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void ExactCallTypesCoverTranslatorScalarsExceptStrings()
    {
        foreach (var scalar in ModeledForms.ScalarTypes)
        {
            var type = Migration.TypeMapper.CalorToCSharp(scalar);
            var call = OnlyCall(Solve(IntegerCall(type, $"{type}:x", "x", "# == #", true)).Tracker);
            Assert.Equal(scalar == "str" ? ObligationStatus.Unsupported : ObligationStatus.Discharged, call.Status);
        }
    }

    [Theory]
    [InlineData("long", "int:x", "x")]
    [InlineData("int", "byte:x", "x")]
    [InlineData("long", "uint:x", "x")]
    [InlineData("ulong", "uint:x", "x")]
    [InlineData("byte", "sbyte:x", "x")]
    [InlineData("ushort", "short:x", "x")]
    [InlineData("uint", "int:x", "x")]
    [InlineData("ulong", "long:x", "x")]
    [InlineData("long", "", "1")]
    [InlineData("byte", "", "1")]
    [InlineData("uint", "", "1")]
    [InlineData("ulong", "", "1U")]
    [InlineData("long", "byte:x", "x + 1")]
    [InlineData("long", "short:x", "-x")]
    [InlineData("byte", "byte:x", "x + x")]
    [InlineData("uint", "uint:x, int:y", "x + y")]
    public void NoArgumentConversions(string type, string caller, string argument)
    {
        foreach (var member in new[] { false, true })
            Assert.Equal(ObligationStatus.Unsupported,
                OnlyCall(Solve(IntegerCall(type, caller, argument, "# == #", member)).Tracker).Status);
    }

    [Theory]
    [InlineData("char")]
    [InlineData("nint")]
    [InlineData("nuint")]
    [InlineData("decimal")]
    [InlineData("float")]
    [InlineData("double")]
    [InlineData("string")]
    [InlineData("Color")]
    [InlineData("@Int64")]
    [InlineData("@UInt32")]
    [InlineData("System.Int64")]
    public void NonScalarAndLookalikeNamesAreNotIntegerEvidence(string type)
    {
        var source = IntegerCall(type, $"{type}:x", "x", "# == #", true);
        if (type is "Color" or "@Int64" or "@UInt32")
            source += $"\n  enum {type}\n    Red";
        Assert.Equal(ObligationStatus.Unsupported, OnlyCall(Solve(source).Tracker).Status);
    }

    [Theory]
    [InlineData("unchecked", "uint:x", "# + (1 + 1) > #")]
    [InlineData("checked", "uint:x", "# + (1 + 1) > #")]
    [InlineData("unchecked", "uint:x", "((1 + 1) + #) / 2 >= # / 2")]
    [InlineData("checked", "uint:x", "((1 + 1) + #) / 2 >= # / 2")]
    [InlineData("unchecked", "uint:x | (# + (1 + 1) < #)", "# < 1")]
    public void UnsignedConstantExpressionCannotProveWrappingIncrement(string mode, string caller, string predicate)
    {
        var source = IntegerCall("uint", caller, "x", predicate, true, mode);
        var options = new CompilationOptions { VerifyContracts = true, VerifyRefinements = true,
            VerificationCacheOptions = new() { Enabled = false }, StatusWriter = TextWriter.Null };
        var result = Program.Compile(source, "wrap.calr", options);
        Assert.True(options.ObligationResults != null, string.Join("\n", result.Diagnostics.Errors));
        var site = OnlyCall(options.ObligationResults);
        Assert.NotEqual(ObligationStatus.Discharged, site.Status);
        if (mode == "unchecked")
            Assert.Equal(caller == "uint:x" ? ObligationStatus.Failed : ObligationStatus.Unsupported, site.Status);
        var box = CompileBox(result.GeneratedCode);
        foreach (var value in new[] { uint.MaxValue - 1, uint.MaxValue })
        {
            var error = Assert.Throws<TargetInvocationException>(() =>
                box.GetMethod("Probe")!.Invoke(Activator.CreateInstance(box), [value]));
            if (mode == "checked")
                Assert.IsType<OverflowException>(error.InnerException);
            else
                Assert.Equal("v", Assert.IsType<ArgumentOutOfRangeException>(error.InnerException).ParamName);
        }
    }

    [Fact]
    public void SubstitutionDoesNotTurnIntParameterIntoUnsignedConstant()
    {
        var (_, tracker) = Solve("""
            module Test
              func M private (int:n, uint:v | (# + n <= 4294967295U)) → bool
                return true
              func Probe public (uint:x) → bool
                !
                return M(1, x)
            """);
        Assert.Equal(ObligationStatus.Failed, OnlyCall(tracker).Status);
    }

    [Fact]
    public void ContradictoryUnsignedCallerCannotDischarge()
    {
        var source = IntegerCall("uint", "uint:x | (# < 0)", "x", "# == #", true);
        Assert.Equal(ObligationStatus.Unsupported, OnlyCall(Solve(source).Tracker).Status);
    }

    [Theory]
    [InlineData("uint", "4294967295u")]
    [InlineData("long", "9223372036854775807L")]
    [InlineData("ulong", "18446744073709551615UL")]
    public void ExplicitlyTypedLiteralRetainsWidthAndSign(string type, string literal)
    {
        var source = IntegerCall(type, "", literal, "# > 0", true);
        Assert.Equal(ObligationStatus.Discharged, OnlyCall(Solve(source).Tracker).Status);
    }

    [Theory]
    [InlineData("byte", 255)]
    [InlineData("sbyte", 127)]
    [InlineData("ushort", 65535)]
    [InlineData("short", 32767)]
    public void NarrowIncrementDoesNotWrapInArgumentOrPredicate(string type, int max)
    {
        var caller = $"{type}:x | (# == {max})";
        foreach (var source in new[] {
            IntegerCall("int", caller, "x + 1", $"# <= {max}", true),
            IntegerCall(type, caller, "x", $"# + 1 <= {max}", true) })
            Assert.Equal(ObligationStatus.Failed, OnlyCall(Solve(source).Tracker).Status);
    }

    private static Type CompileBox(string code)
    {
        var compilation = CSharpCompilation.Create("Calls_" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(GeneratedCSharpCompiler.GlobalUsingsPreamble + code)],
            GeneratedCSharpCompiler.References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emission = compilation.Emit(stream);
        Assert.True(emission.Success, string.Join("\n", emission.Diagnostics));
        return Assembly.Load(stream.ToArray()).GetType("Box")!;
    }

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
                var type = CompileBox(result.GeneratedCode);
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
                    _ => type.Assembly.GetType("Checks")!.GetMethod("Static")!.Invoke(null, [-1])
                });
                Assert.IsType<ArgumentOutOfRangeException>(error.InnerException);
            }
            Assert.NotEmpty(directory.EnumerateFiles("*.json", SearchOption.AllDirectories));
        }
        finally { directory.Delete(true); }
    }
}
