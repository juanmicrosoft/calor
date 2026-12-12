using System.Reflection;
using System.Runtime.Loader;
using Calor.Compiler.Analysis;
using Calor.Compiler.Analysis.Dataflow;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Migration;
using Calor.Compiler.Parsing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

public sealed class CanonicalOperatorIndexerTests
{
    [Theory]
    [InlineData("! cw", false)]
    [InlineData("!", true)]
    [InlineData("", true)]
    public void OperatorRows_EnforceDeclaredEffectsWithoutWeakeningTheMissingHeaderContract(
        string row, bool invalid)
    {
        var source = $$"""
            module OperatorRows
              class Box
                op implicit (Box:value) → int
                  {{row}}
                  System.Console.WriteLine("operator")
                  return 1
            """;
        foreach (var candidate in OperatorCandidates(source, row.Length == 0))
        {
            var compiled = Program.Compile(candidate);
            Assert.Equal(invalid, compiled.HasErrors);
            if (invalid)
                Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == (row.Length == 0
                    ? DiagnosticCode.MissingBoundaryEffectRow : DiagnosticCode.ForbiddenEffect));
            else
            {
                var module = Parse(candidate);
                var diagnostics = new DiagnosticBag();
                var bound = new Calor.Compiler.Binding.Binder(diagnostics).Bind(module);
                var op = Assert.Single(bound.Functions);
                Assert.Equal(BoundMemberKind.OperatorOverload, op.MemberKind);
                Assert.Contains("io:console_write", op.DeclaredEffects);
                var pass = new EffectEnforcementPass(diagnostics);
                pass.Enforce(module);
                Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
                var fact = Assert.Single(pass.DeclarationFacts).Value;
                Assert.True(fact.HasDeclaration);
                Assert.Equal("io:console_write", fact.InferredRow.ToDisplayString());
            }
        }
    }

    [Theory]
    [InlineData("! alloc, throw", false)]
    [InlineData("! alloc", true)]
    [InlineData("! throw", true)]
    [InlineData("!", true)]
    [InlineData("", true)]
    public void OperatorRows_KeepAllocationAndThrowCharges(string row, bool invalid)
    {
        var source = $$"""
            module ThrowingOperator
              class Box
                op implicit (Box:value) → int
                  {{row}}
                  throw new System.InvalidOperationException("original")
            """;
        foreach (var candidate in OperatorCandidates(source, row.Length == 0))
        {
            var compiled = Program.Compile(candidate);
            Assert.Equal(invalid, compiled.HasErrors);
            if (invalid)
                Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == (row.Length == 0
                    ? DiagnosticCode.MissingBoundaryEffectRow : DiagnosticCode.ForbiddenEffect));
            else
                Assert.Equal(42, Execute(compiled.GeneratedCode, assembly =>
                {
                    var type = assembly.GetType("Box", throwOnError: true)!;
                    var exception = Assert.Throws<TargetInvocationException>(() =>
                        type.GetMethod("op_Implicit")!.Invoke(null, [Activator.CreateInstance(type)]));
                    Assert.Equal("original", Assert.IsType<InvalidOperationException>(exception.InnerException).Message);
                    return 42;
                }));
        }
    }

    [Theory]
    [InlineData("! cw", false)]
    [InlineData("!", true)]
    public void OperatorRows_StillChargeTheActualCaller(string callerRow, bool invalid)
    {
        var source = $$"""
            module OperatorCaller
              class Box
                op explicit (Box:value) → int
                  ! cw
                  System.Console.WriteLine("operator")
                  return 1
              func Run public (Box:value) → int
                {{callerRow}}
                return (int)value
            """;
        var compiled = Program.Compile(source);
        Assert.Equal(invalid, compiled.HasErrors);
        if (invalid)
            Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
                && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("return value")]
    [InlineData("let int:converted = value\n    return converted")]
    [InlineData("var int:converted = 0\n    set converted value\n    return converted")]
    [InlineData("return new int[] { value }[0]")]
    [InlineData("return true ? value : 0")]
    [InlineData("return new Receiver() { Value = value }.Value")]
    [InlineData("return Take(value)")]
    [InlineData("return Take(value: value)")]
    [InlineData("return new Receiver(value).Value")]
    [InlineData("return Identity<int>(value)")]
    [InlineData("return TakeMany(value, value)")]
    [InlineData("return TakeOptional(value)")]
    [InlineData("return TakeNamed(other: 0, value: value)")]
    [InlineData("Take(value)\n    return 7")]
    [InlineData("return new Receiver(0).Take(value)")]
    [InlineData("let IReceiver:receiver = new Receiver(0)\n    return receiver.Take(value)")]
    public void OperatorRows_ChargeImplicitReceivingConversions(string body)
    {
        foreach (var row in new[] { "!", "! cw" })
        {
            var source = $$"""
                module ImplicitOperatorCaller
                  class Box
                    op implicit (Box:value) → int
                      ! cw
                      System.Console.WriteLine("operator")
                      return 7
                  interface IReceiver
                    func Take (int:value) → int
                      !
                  class Receiver
                    implements IReceiver
                    field int:Value public
                    ctor ()
                    ctor (int:value)
                      set this.Value value
                    func Take public (int:value) → int
                      !
                      return value
                  func Take public (int:value) → int
                    !
                    return value
                  func Identity<T> public (T:value) → T
                    !
                    return value
                  func TakeMany public (params int[]:values) → int
                    !
                    return values[0]
                  func TakeOptional public (int:value, int:other = 0) → int
                    !
                    return value + other
                  func TakeNamed public (int:value, int:other) → int
                    !
                    return value + other
                  func Run public (Box:value) → int
                    {{(row == "!" ? "! alloc, mut" : "! cw, alloc, mut")}}
                    {{body}}
                """;
            var compiled = Program.Compile(source);
            if (body.StartsWith("return Take(", StringComparison.Ordinal))
            {
                var proof = CallGraphAnalysis.ResolveOperatorCalls(Parse(source));
                Assert.True(proof.SelectedCalls.Values.Any(call => call.UsesUserDefinedConversion),
                    string.Join("\n", proof.SelectedCalls.Select(pair =>
                        $"{pair.Key}: {pair.Value.Declaration.GetType().Name}, conversion={pair.Value.UsesUserDefinedConversion}"))
                    + string.Join("\n", proof.Failures));
            }
            Assert.True((row == "!") == compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
            if (row == "!")
                Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
                    && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
            else
                Assert.Equal(7, Execute(compiled.GeneratedCode, assembly =>
                {
                    var box = Activator.CreateInstance(assembly.GetType("Box", throwOnError: true)!);
                    return Convert.ToInt64(Assert.Single(assembly.GetTypes(), type => type.GetMethod("Run") != null)
                        .GetMethod("Run")!.Invoke(null, [box]));
                }));
        }
    }

    [Theory]
    [InlineData("value + 1", "int", "7")]
    [InlineData("value + 2147483648", "long", "8")]
    [InlineData("-value", "int", "9")]
    public void OperatorRows_ChargeOnlyTheSelectedOverload(string expression, string resultType, string expected)
    {
        var source = $$"""
            module SelectedOperatorCaller
              class Box
                op + (Box:value, int:other) → int
                  !
                  return 7
                op + (Box:value, long:other) → long
                  ! cw
                  System.Console.WriteLine("long")
                  return 8L
                op - (Box:value) → int
                  ! cw
                  System.Console.WriteLine("negate")
                  return 9
              func Run public (Box:value) → {{resultType}}
                !
                return {{expression}}
            """;
        var compiled = Program.Compile(source);
        Assert.True((expected != "7") == compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
        if (expected == "7")
            Assert.Equal(7, Execute(compiled.GeneratedCode, assembly =>
            {
                var box = Activator.CreateInstance(assembly.GetType("Box", throwOnError: true)!);
                return Convert.ToInt64(Assert.Single(assembly.GetTypes(), type => type.GetMethod("Run") != null)
                    .GetMethod("Run")!.Invoke(null, [box]));
            }));
        else
        {
            Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect);
            var accepted = Program.Compile(
                source.Replace("    !\n    return", "    ! cw\n    return", StringComparison.Ordinal));
            Assert.False(accepted.HasErrors, string.Join("\n", accepted.Diagnostics));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OperatorRows_ReceivingConversionSelectsTheCallableBeforeChargingEffects(bool constructor)
    {
        var source = $$"""
                module SelectedReceivingConversion
                  class Box
                    op implicit (Box:value) → int
                      ! cw
                      System.Console.WriteLine("conversion")
                      return 7
                  class Receiver
                    field int:Value public
                    ctor (int:value)
                      set this.Value value
                    ctor (object:value)
                      set this.Value 99
                  func Take public (int:value) → int
                    !
                    return value
                  func Take public (object:value) → int
                    !
                    return 99
                  func Run public (Box:value) → int
                    ! cw, alloc, mut
                    return {{(constructor ? "new Receiver(value).Value" : "Take(value)")}}
                """;
        var compiled = Program.Compile(source);
        Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
        Assert.Equal(7, Execute(compiled.GeneratedCode, assembly =>
        {
            var box = Activator.CreateInstance(assembly.GetType("Box", throwOnError: true)!);
            return Convert.ToInt64(Assert.Single(assembly.GetTypes(), type => type.GetMethod("Run") != null)
                .GetMethod("Run")!.Invoke(null, [box]));
        }));
        var denied = Program.Compile(source.Replace("! cw, alloc, mut", "! alloc, mut", StringComparison.Ordinal));
        Assert.Contains(denied.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
            && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("explicit", "value")]
    [InlineData("implicit", "ref value")]
    public void OperatorRows_InvalidArgumentConversionsRemainRejected(string kind, string argument)
    {
        var source = $$"""
                module InvalidArgumentConversion
                  class Box
                    op {{kind}} (Box:value) → int
                      !
                      return 7
                  func Take public ({{(argument.StartsWith("ref", StringComparison.Ordinal) ? "ref " : "")}}int:value) → int
                    !
                    return value
                  func Run public (Box:value) → int
                    !
                    return Take({{argument}})
                """;
        var compiled = Program.Compile(source);
        Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.NoMatchingOverload);
    }

    [Theory]
    [InlineData("color.Take(value)", "0,1")]
    [InlineData("color.Take(value: value)", "0,1")]
    [InlineData("color.TakeOptional(value)", "0,1")]
    [InlineData("color.TakeNamed(other: 0, value: value)", "0,2,1")]
    [InlineData("color.TakeMany(value, value)", "0,1,1")]
    [InlineData("color.TakeGeneric<int>(other: 0, value: value)", "0,2,1")]
    public void OperatorRows_EnumExtensionReceivingConversionsRetainReceiverAndCallerCharges(
        string call, string parameterOrder)
    {
        var source = $$"""
            module ExtensionReceivingConversion
              enum Color
                Red
              class Box
                op implicit (Box:value) → int
                  ! cw
                  System.Console.WriteLine("conversion")
                  return 7
              module ColorExtensions
                func Take public (this Color:color, int:value) → int
                  !
                  return value
                func Take public (this Color:color, object:value) → int
                  !
                  return 99
                func TakeOptional public (this Color:color, int:value, int:other = 0) → int
                  !
                  return value + other
                func TakeNamed public (this Color:color, int:value, int:other) → int
                  !
                  return value + other
                func TakeMany public (this Color:color, params int[]:values) → int
                  !
                  return values[0]
                func TakeGeneric<T> public (this Color:color, int:value, T:other) → int
                  !
                  return value
              func Run public (Color:color, Box:value) → int
                ! cw, alloc
                return {{call}}
            """;
        var compiled = Program.Compile(source);
        Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
        var diagnostics = new DiagnosticBag();
        var bound = new Calor.Compiler.Binding.Binder(diagnostics).Bind(Parse(source));
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        var selectedCall = Assert.Single(BoundNodeHelpers.DescendantsAndSelf(
            bound.Functions.Single(function => function.Symbol.Name == "Run")).OfType<BoundCallExpression>());
        Assert.True(selectedCall.IsSourceExtensionCall);
        Assert.Equal(parameterOrder, string.Join(",",
            Assert.Single(selectedCall.SelectedOverloadMatches).Arguments.Select(argument => argument.ParameterIndex)));
        Assert.Equal(7, Execute(compiled.GeneratedCode, assembly =>
        {
            var box = Activator.CreateInstance(assembly.GetType("Box", throwOnError: true)!);
            var color = Enum.ToObject(assembly.GetType("Color", throwOnError: true)!, 0);
            return Convert.ToInt64(Assert.Single(assembly.GetTypes(), type => type.GetMethod("Run") != null)
                .GetMethod("Run")!.Invoke(null, [color, box]));
        }));
        var denied = Program.Compile(source.Replace("! cw, alloc", "! alloc", StringComparison.Ordinal));
        Assert.Contains(denied.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
            && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("explicit", "value")]
    [InlineData("implicit", "ref value")]
    public void OperatorRows_EnumExtensionInvalidReceivingConversionsRemainRejected(string kind, string argument)
    {
        var compiled = Program.Compile($$"""
            module InvalidExtensionConversion
              enum Color
                Red
              class Box
                op {{kind}} (Box:value) → int
                  !
                  return 7
              module Extensions
                func Take (this Color:color, {{(argument.StartsWith("ref", StringComparison.Ordinal) ? "ref " : "")}}int:value) → int
                  !
                  return value
              func Run public (Color:color, Box:value) → int
                !
                return color.Take({{argument}})
            """);
        Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.NoMatchingOverload);
    }

    [Fact]
    public void OperatorRows_AmbiguousEnumExtensionConversionsDoNotFallBackToObject()
    {
        var compiled = Program.Compile("""
            module AmbiguousExtensionConversion
              enum Color
                Red
              class Box
                op implicit (Box:value) → int
                  !
                  return 7
                op implicit (Box:value) → string
                  !
                  return "seven"
              module Extensions
                func Take (this Color:color, int:value) → int
                  !
                  return value
                func Take (this Color:color, string:value) → int
                  !
                  return 8
                func Take (this Color:color, object:value) → int
                  !
                  return 99
              func Run public (Color:color, Box:value) → int
                !
                return color.Take(value)
            """);
        Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.AmbiguousOverload);
    }

    [Fact]
    public void OperatorRows_EnumExtensionReceivingConversionsChargeTheSelectedCallee()
    {
        const string source = """
            module EffectfulExtensionConversion
              enum Color
                Red
              class Box
                op implicit (Box:value) → int
                  !
                  return 7
              module Extensions
                func Take (this Color:color, int:value) → int
                  ! cw
                  System.Console.WriteLine("callee")
                  return value
                func Take (this Color:color, object:value) → int
                  !
                  return 99
              func Run public (Color:color, Box:value) → int
                !
                return color.Take(value)
            """;
        var denied = Program.Compile(source);
        Assert.Contains(denied.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
            && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
        var compiled = Program.Compile(source.Replace("    !\n    return color", "    ! cw\n    return color", StringComparison.Ordinal));
        Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
        Assert.Equal(7, Execute(compiled.GeneratedCode, assembly =>
        {
            var box = Activator.CreateInstance(assembly.GetType("Box", throwOnError: true)!);
            var color = Enum.ToObject(assembly.GetType("Color", throwOnError: true)!, 0);
            return Convert.ToInt64(Assert.Single(assembly.GetTypes(), type => type.GetMethod("Run") != null)
                .GetMethod("Run")!.Invoke(null, [color, box]));
        }));
    }

    [Fact]
    public void OperatorRows_AmbiguousReceivingConversionsDoNotFallBackToObject()
    {
        var compiled = Program.Compile("""
                module AmbiguousArgumentConversion
                  class Box
                    op implicit (Box:value) → int
                      !
                      return 7
                    op implicit (Box:value) → string
                      !
                      return "seven"
                  func Take public (int:value) → int
                    !
                    return value
                  func Take public (string:value) → int
                    !
                    return 8
                  func Take public (object:value) → int
                    !
                    return 99
                  func Run public (Box:value) → int
                    !
                    return Take(value)
                """);
        Assert.True(compiled.HasErrors, compiled.GeneratedCode);
        Assert.Contains(compiled.Diagnostics, diagnostic =>
            diagnostic.Code is DiagnosticCode.AmbiguousOverload or DiagnosticCode.NoMatchingOverload);
    }

    [Fact]
    public void OperatorRows_SdkLocalFunctionsKeepReceivingConversionsAndCallerCharges()
    {
        const string source = """
            module LocalReceivingConversion
              class Box
                op implicit (Box:value) → int
                  ! cw
                  System.Console.WriteLine("conversion")
                  return 7
              func Take (int:value) → int
                !
                return value
              func Run public (Box:value) → int
                ! alloc, mut
                System.GC.KeepAlive(value)
                return Take(value)
            """;
        foreach (var candidate in new[] { source,
                     source.Replace("! alloc, mut", "! alloc, mut, cw", StringComparison.Ordinal) })
        {
            var parsed = Parse(candidate);
            var take = Assert.Single(parsed.Functions, function => function.Name == "Take");
            var run = Assert.Single(parsed.Functions, function => function.Name == "Run");
            var moved = parsed.With(module =>
            {
                module.Functions = [run];
                module.Items = parsed.Items.Where(item => !ReferenceEquals(item, take)).ToArray();
            });
            var module = ReplaceRunBody(moved,
            [
                new LocalFunctionStatementNode(run.Body[0].Span, take),
                run.Body[1]
            ]);
            var diagnostics = new DiagnosticBag();
            new Calor.Compiler.Binding.Binder(diagnostics).Bind(module);
            new EffectEnforcementPass(diagnostics).Enforce(module);
            if (candidate == source)
                Assert.Contains(diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
                    && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
            else
            {
                Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
                Assert.Equal(7, Execute(new Calor.Compiler.CodeGen.CSharpEmitter().Emit(module), assembly =>
                {
                    var box = Activator.CreateInstance(assembly.GetType("Box", throwOnError: true)!);
                    return Convert.ToInt64(Assert.Single(assembly.GetTypes(), type => type.GetMethod("Run") != null)
                        .GetMethod("Run")!.Invoke(null, [box]));
                }));
            }
        }
    }

    [Fact]
    public void OperatorRows_UnprovenArgumentOriginsAreNotPurityEvidence()
    {
        var parsed = Parse("""
            module SharedArgumentOrigin
              class Box
                op implicit (Box:value) → int
                  !
                  return 7
              func Take (int:value) → int
                ! cw
                System.Console.WriteLine("callee")
                return value
              func Take (object:value) → int
                !
                return 99
              func Run public (Box:value) → int
                !
                Take(value)
                return Take(value)
            """);
        var run = Assert.Single(parsed.Functions, function => function.Name == "Run");
        var first = Assert.IsType<ExpressionStatementNode>(run.Body[0]);
        var firstCall = Assert.IsType<CallExpressionNode>(first.Expression);
        var returned = Assert.IsType<ReturnStatementNode>(run.Body[1]);
        var secondCall = Assert.IsType<CallExpressionNode>(returned.Expression);
        var sharedCall = secondCall.CopyMetadataTo(new CallExpressionNode(secondCall.Span,
            secondCall.Target, firstCall.Arguments, secondCall.ArgumentNames, secondCall.ArgumentModifiers,
            secondCall.TypeArguments, secondCall.CalleeSpan, secondCall.ReceiverSpan));
        var module = parsed.With(update =>
        {
            var replacement = run.CopyMetadataTo(new FunctionNode(run.Span, run.Id, run.Name, run.Visibility,
                run.Parameters, run.Output, run.Effects, run.Preconditions, run.Postconditions,
                [first, new ReturnStatementNode(returned.Span, sharedCall)], run.Attributes));
            update.Functions = parsed.Functions.Select(function => ReferenceEquals(function, run) ? replacement : function).ToArray();
            update.Items = parsed.Items.Select(item => ReferenceEquals(item, run) ? replacement : item).ToArray();
        });
        var diagnostics = new DiagnosticBag();
        new Calor.Compiler.Binding.Binder(diagnostics).Bind(module);
        new EffectEnforcementPass(diagnostics).Enforce(module);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
            && diagnostic.Message.Contains("no unique Calor argument origin", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OperatorRows_ConstructorChainingUsesTheSelectedReceivingConversion(bool effectful)
    {
        var compiled = Program.Compile($$"""
            module ChainedReceivingConversion
              class Box
                op implicit (Box:value) → int
                  {{(effectful ? "! cw" : "!")}}
                  {{(effectful ? "System.Console.WriteLine(\"conversion\")" : "")}}
                  return 7
              class Base
                field int:Value public
                ctor (int:value)
                  set this.Value value
              class Derived
                extends Base
                ctor (Box:value)
                  base(value)
              func Run public (Box:value) → int
                ! alloc, mut
                return new Derived(value).Value
            """);
        if (effectful)
        {
            Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ConstructorEffectContractUnavailable);
            Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
                && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
            return;
        }
        Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
        Assert.Equal(7, Execute(compiled.GeneratedCode, assembly =>
        {
            var box = Activator.CreateInstance(assembly.GetType("Box", throwOnError: true)!);
            return Convert.ToInt64(Assert.Single(assembly.GetTypes(), type => type.GetMethod("Run") != null)
                .GetMethod("Run")!.Invoke(null, [box]));
        }));
    }

    [Theory]
    [InlineData("&&", "&")]
    [InlineData("||", "|")]
    public void OperatorRows_ChargeShortCircuitTruthOperators(string logical, string bitwise)
    {
        var source = $$"""
            module TruthOperatorCaller
              class Box
                op true (Box:value) → bool
                  ! cw
                  System.Console.WriteLine("true")
                  return true
                op false (Box:value) → bool
                  ! cw
                  System.Console.WriteLine("false")
                  return false
                op {{bitwise}} (Box:left, Box:right) → Box
                  !
                  return left
              func Run public (Box:left, Box:right) → Box
                !
                return left {{logical}} right
            """;
        var denied = Program.Compile(source);
        Assert.Contains(denied.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
            && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
        var accepted = Program.Compile(
            source.Replace("    !\n    return left", "    ! cw\n    return left", StringComparison.Ordinal));
        Assert.False(accepted.HasErrors, string.Join("\n", accepted.Diagnostics));
    }

    [Theory]
    [InlineData("FEATURE")]
    [InlineData("!FEATURE")]
    public void OperatorRows_ChargeConversionsInEveryConditionalBranch(string condition)
    {
        var source = $$"""
            module ConditionalOperatorCaller
              class Box
                op explicit (Box:value) → int
                  ! cw
                  System.Console.WriteLine("operator")
                  return 7
              class Calls
                pp {{condition}}
                  func Run public static (Box:value) → int
                    !
                    return (int)value
            """;
        var denied = Program.Compile(source);
        Assert.Contains(denied.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
            && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
        var accepted = Program.Compile(
            source.Replace("        !\n", "        ! cw\n", StringComparison.Ordinal));
        Assert.False(accepted.HasErrors, string.Join("\n", accepted.Diagnostics));
    }

    [Fact]
    public void OperatorRows_ConditionalDeclarationsRetainBothSelectedIdentities()
    {
        var source = """
            module ConditionalOperatorDeclarations
              class Box
                pp FEATURE
                  op explicit (Box:value) → int
                    ! cw
                    System.Console.WriteLine("feature")
                    return 7
                pp else
                  op explicit (Box:value) → int
                    ! cw
                    System.Console.WriteLine("other")
                    return 8
              func Run public (Box:value) → int
                !
                return (int)value
            """;
        var module = Parse(source);
        var graph = CallGraphAnalysis.Build(module);
        var run = Assert.Single(module.Functions);
        var cast = Assert.IsType<ReturnStatementNode>(Assert.Single(run.Body)).Expression!;
        var expected = CallGraphAnalysis.EnumerateOperators(Assert.Single(module.Classes))
            .Select(op => $"Box.{op.Id}").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(2, expected.Length);
        Assert.Equal(expected, graph.OperatorCalls(cast).Order(StringComparer.Ordinal));
        var denied = Program.Compile(source);
        Assert.Contains(denied.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect);
        var accepted = Program.Compile(
            source.Replace("    !\n    return", "    ! cw\n    return", StringComparison.Ordinal));
        Assert.False(accepted.HasErrors, string.Join("\n", accepted.Diagnostics));
    }

    [Fact]
    public void OperatorRows_UnexhaustedConditionalAnalysisFailsExplicitly()
    {
        var compiled = Program.Compile("""
            module ConditionalOperatorBound
              class Box
                op explicit (Box:value) → int
                  !
                  return 7
              class Calls
                pp A || B || C || D || E || F || G || H || I
                  func Run public static (Box:value) → int
                    !
                    return (int)value
            """);
        Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
            && diagnostic.Message.Contains("preprocessor condition symbols", StringComparison.Ordinal));
    }

    // Nine condition symbols: more than the exhaustive bound. The operator is effectful
    // only when A is defined.
    private const string StatedConfigurationSource = """
        module StatedConfigurationOperator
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

    [Fact]
    public void OperatorRows_StatedConfiguration_BindsThatConfigurationBeyondTheExhaustiveBound()
    {
        var exhaustive = Program.Compile(StatedConfigurationSource, "Stated.calr", new CompilationOptions());
        Assert.Contains(exhaustive.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
            && diagnostic.Message.Contains("preprocessor condition symbols", StringComparison.Ordinal));

        var withoutA = Program.Compile(StatedConfigurationSource, "Stated.calr",
            new CompilationOptions { PreprocessorSymbols = ["B", "TRACE"] });
        Assert.False(withoutA.HasErrors, string.Join("\n", withoutA.Diagnostics));

        // The stated configuration is checked, not waived: with A the cast runs the
        // printing operator, and the pure caller is rejected for cw.
        var withA = Program.Compile(StatedConfigurationSource, "Stated.calr",
            new CompilationOptions { PreprocessorSymbols = ["A"] });
        Assert.Contains(withA.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
            && diagnostic.Message.Contains("cw", StringComparison.Ordinal));
        Assert.DoesNotContain(withA.Diagnostics, diagnostic =>
            diagnostic.Message.Contains("preprocessor condition symbols", StringComparison.Ordinal));
    }

    // MediatR's NotificationHandlerExecutor shape (#1647): a lambda passed to a positional
    // record declared in another module. The caller declares ! unknown because a
    // cross-module record construction is not given a contract; the lambda must still
    // be mapped to the record parameter, whose row it has to fit.
    [Theory]
    [InlineData("! unknown", "(int:v) => v + 1", false)]
    [InlineData("!", "(int:v) => v + 1", false)]
    [InlineData("!", "(int:v) => System.Console.ReadLine()!.Length + v", true)]
    public void RecordPrimaryConstructor_InAnotherModule_BindsItsCallbackArgument(
        string callbackRow, string lambda, bool rejected)
    {
        var directory = Path.Combine(Path.GetTempPath(), "calor-record-companion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "a.calr"), $$"""
                module Records Records
                  record Executor public (object:Instance, Func<int, int>:Callback {{callbackRow}})

                """);
            File.WriteAllText(Path.Combine(directory, "b.calr"), $$"""
                module Callers Callers
                  class Make public
                    func Build public static (string:x) → Records.Executor
                      ! unknown
                      return new Records.Executor(x, {{lambda}})

                """);
            var diagnostics = new DiagnosticBag();
            CompilationDriver.CompileAll(
                Directory.GetFiles(directory, "*.calr").Order(StringComparer.Ordinal)
                    .Select(path => new FileInfo(path)).ToList(),
                _ => new CompilationOptions { EnforceEffects = true, UnknownCallPolicy = UnknownCallPolicy.Strict },
                crossModuleEnforcement: true, crossModulePolicy: UnknownCallPolicy.Strict,
                diagnosticSink: diagnostics);
            Assert.DoesNotContain(diagnostics, diagnostic =>
                diagnostic.Message.Contains("has no Calor declaration origin", StringComparison.Ordinal));
            if (rejected)
                Assert.Contains(diagnostics, diagnostic => diagnostic.IsError
                    && diagnostic.Message.Contains("cr", StringComparison.Ordinal));
            else
                Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(UnaryOperator.PostIncrement)]
    [InlineData(UnaryOperator.PreIncrement)]
    public void OperatorRows_ChargeSdkIncrementNodes(UnaryOperator update)
    {
        const string source = """
            module IncrementOperatorCaller
              class Box
                op ++ (Box:value) → Box
                  ! cw
                  System.Console.WriteLine("increment")
                  return value
              func Run public (Box:value) → Box
                !
                System.GC.KeepAlive(value)
                return value
            """;
        foreach (var candidate in new[] { source, source.Replace("    !\n", "    ! cw, mut\n", StringComparison.Ordinal) })
        {
            var parsed = Parse(candidate);
            var run = Assert.Single(parsed.Functions);
            var returned = Assert.IsType<ReturnStatementNode>(run.Body[1]);
            var updateSpan = run.Body[0].Span;
            var body = new StatementNode[]
            {
                new ExpressionStatementNode(updateSpan,
                    new UnaryOperationNode(updateSpan, update, new ReferenceNode(updateSpan, "value"))),
                returned
            };
            var module = ReplaceRunBody(parsed, body);
            var diagnostics = new DiagnosticBag();
            _ = new Calor.Compiler.Binding.Binder(diagnostics).Bind(module);
            new EffectEnforcementPass(diagnostics).Enforce(module);
            if (candidate == source)
                Assert.Contains(diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
                    && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
            else
                Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OperatorRows_ChargeAssignmentOutputConversions(bool sdkCompound)
    {
        var source = """
            module CompoundOperatorCaller
              class Box
                op + (Box:value, int:other) → Result
                  ! alloc
                  return new Result()
              class Result
                op implicit (Result:value) → Box
                  ! cw
                  System.Console.WriteLine("output")
                  return null
              func Run public (Box:value) → Box
                ! alloc, mut
                set value value + 1
                return value
            """;
        foreach (var candidate in new[] { source,
                     source.Replace("    ! alloc, mut", "    ! alloc, mut, cw", StringComparison.Ordinal) })
        {
            var module = Parse(candidate);
            if (sdkCompound)
            {
                var run = Assert.Single(module.Functions);
                var assignment = Assert.IsType<AssignmentStatementNode>(run.Body[0]);
                var addition = Assert.IsType<BinaryOperationNode>(assignment.Value);
                module = ReplaceRunBody(module,
                [
                    new CompoundAssignmentStatementNode(assignment.Span, assignment.Target,
                        CompoundAssignmentOperator.Add, addition.Right),
                    run.Body[1]
                ]);
            }
            var diagnostics = new DiagnosticBag();
            new EffectEnforcementPass(diagnostics).Enforce(module);
            if (candidate == source)
                Assert.Contains(diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect
                    && diagnostic.Message.Contains("Run", StringComparison.Ordinal));
            else
                Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        }
    }

    private static ModuleNode ReplaceRunBody(ModuleNode parsed, IReadOnlyList<StatementNode> body)
    {
        var run = Assert.Single(parsed.Functions);
        var function = run.CopyMetadataTo(new FunctionNode(run.Span, run.Id, run.Name, run.Visibility, run.Parameters,
            run.Output, run.Effects, run.Preconditions, run.Postconditions, body, run.Attributes));
        return parsed.With(module =>
        {
            module.Functions = [function];
            module.Items = parsed.Items.Select(item => ReferenceEquals(item, run) ? function : item).ToArray();
        });
    }

    [Theory]
    [InlineData("return 1\n      ! cw")]
    [InlineData("! cw\n      ! alloc\n      return 1")]
    public void OperatorRows_RejectLateAndDuplicateHeaders(string body)
    {
        var diagnostics = new DiagnosticBag();
        _ = new Parser(new Lexer($"module InvalidRows\n  class Box\n    op implicit (Box:value) → int\n      {body}",
            diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.Contains(diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.UnexpectedToken);
    }

    [Fact]
    public void OperatorRows_DoNotAuthorizeUnknownCalls()
    {
        const string invalidConversion = """
            module UnknownOperator
              class Box
                op implicit (Box:value) → object
                  ! alloc, mut, cw, throw
                  return System.Globalization.CultureInfo.InvariantCulture
            """;
        _ = Parse(invalidConversion);
        var invalid = Program.Compile(invalidConversion);
        Assert.True(invalid.HasErrors);
        Assert.Contains(invalid.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.CodeGenCompilationError
            && diagnostic.Message.Contains("CS0553", StringComparison.Ordinal));
        Assert.DoesNotContain(invalid.Diagnostics, diagnostic => diagnostic.Code is
            DiagnosticCode.UnknownExternalCall or DiagnosticCode.ForbiddenEffect);

        const string source = """
            module UnknownOperator
              class Box
                op implicit (Box:value) → System.Globalization.CultureInfo
                  ! alloc, mut, cw, throw
                  return System.Globalization.CultureInfo.CurrentCulture
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var parsed = Parse(candidate);
            var compiled = Program.Compile(candidate);
            Assert.True(compiled.HasErrors);
            Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.UnknownExternalCall
                && diagnostic.Message.Contains("get_CurrentCulture", StringComparison.Ordinal));
            Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect);
            Assert.DoesNotContain(compiled.Diagnostics,
                diagnostic => diagnostic.Code == DiagnosticCode.CodeGenCompilationError);
            Assert.Equal(1, Execute(new CSharpEmitter().Emit(parsed), assembly =>
            {
                var box = assembly.GetType("Box", throwOnError: true)!;
                var result = box.GetMethod("op_Implicit")!.Invoke(null, [Activator.CreateInstance(box)]);
                return ReferenceEquals(System.Globalization.CultureInfo.CurrentCulture, result) ? 1 : 0;
            }));
        }
    }

    [Fact]
    public void OperatorRows_ExplicitPureGetterContractRetainsItsClrResult()
    {
        const string source = """
            module KnownOperator
              class Box
                op implicit (Box:value) → System.Globalization.CultureInfo
                  !
                  return System.Globalization.CultureInfo.InvariantCulture
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            _ = Parse(candidate);
            var compiled = Program.Compile(candidate);
            Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
            Assert.Equal(1, Execute(compiled.GeneratedCode, assembly =>
            {
                var box = assembly.GetType("Box", throwOnError: true)!;
                var result = box.GetMethod("op_Implicit")!.Invoke(null, [Activator.CreateInstance(box)]);
                return ReferenceEquals(System.Globalization.CultureInfo.InvariantCulture, result) ? 1 : 0;
            }));
        }
    }

    [Theory]
    [InlineData("System.DateTime", "System.TimeSpan", true)]
    [InlineData("System.Data.SqlTypes.SqlInt32", "System.Data.SqlTypes.SqlInt32", false)]
    public void OperatorRows_MetadataOperatorsRequireExistingContracts(string leftType, string rightType, bool known)
    {
        var source = $$"""
            module MetadataOperatorBody
              class Box
                field {{leftType}}:Left public
                field {{rightType}}:Right public
                op implicit (Box:value) → {{leftType}}
                  ! alloc, mut, cw, throw
                  return value.Left + value.Right
            """;
        var compiled = Program.Compile(source);
        var module = Parse(source);
        var op = Assert.Single(Assert.Single(module.Classes).OperatorOverloads);
        var expression = Assert.IsType<ReturnStatementNode>(Assert.Single(op.Body)).Expression!;
        var key = Assert.Single(CallGraphAnalysis.Build(module).ExternalOperatorCalls(expression));
        Assert.False(key.FromStringFallback);
        Assert.Equal("op_Addition", key.MemberName);
        Assert.Equal(!known, new EffectResolver().Resolve(key).Status == EffectResolutionStatus.Unknown);
        if (known)
            Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
        else
        {
            Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.UnknownExternalCall
                && diagnostic.Message.Contains("op_Addition", StringComparison.Ordinal));
            Assert.Contains(compiled.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect);
        }
    }

    [Fact]
    public void OperatorRows_BuiltinDecimalOperationsDoNotInventMetadataCalls()
    {
        var compiled = Program.Compile("""
            module DecimalOperatorBody
              class Box
                op implicit (Box:value) → decimal
                  !
                  return 1m + 2m
            """);
        Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
    }

    [Fact]
    public void OperatorRows_SynthesisDoesNotInventHeadersForUserDeclarations()
    {
        var module = Parse("""
            module MissingOperatorHeader
              class Box
                op implicit (Box:value) → int
                  ! cw
                  System.Console.WriteLine("operator")
                  return 1
            """);
        module.Classes.Single().OperatorOverloads.Single().Effects = null;
        Assert.True(EffectEnforcementPass.SynthesizeDeclaredRows(module));
        Assert.Null(Assert.Single(module.Classes.Single().OperatorOverloads).Effects);
        var diagnostics = new DiagnosticBag();
        new EffectEnforcementPass(diagnostics).Enforce(module);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OperatorRows_ConverterCorrelatesDistinctOverloadedRows(bool nested)
    {
        const string declaration = """
            public class Box
            {
                public static int operator +(Box value, int other)
                {
                    System.Console.WriteLine("original");
                    return other;
                }
                public static int operator +(Box value, long other)
                {
                    throw new System.InvalidOperationException("original");
                }
            }
            """;
        var original = nested ? "public class Outer {\n" + declaration + "\n}" : declaration;
        var converted = new CSharpToCalorConverter().Convert(original);
        Assert.True(converted.Success, string.Join("\n", converted.Issues));
        Assert.Empty(converted.Losses);
        RawFrameAssertions.AssertFramed(converted.CalorSource!, present: false);
        foreach (var candidate in new[] { converted.CalorSource!, new CalorEmitter().Emit(Parse(converted.CalorSource!)) })
        {
            var module = Parse(candidate);
            var operators = CallGraphAnalysis.EnumerateClasses(module).SelectMany(CallGraphAnalysis.EnumerateOperators)
                .ToArray();
            Assert.Equal(2, operators.Length);
            Assert.Contains("console_write", operators[0].Effects!.Effects["io"]);
            Assert.DoesNotContain("io", operators[1].Effects!.Effects.Keys);
            var compiled = Program.Compile(candidate);
            Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
        }
    }

    private const string Money = """
        module Operators
          class Money
            property long:Cents
              get
            ctor (long:cents)
              set Cents cents
            op + (Money:a, Money:b) → Money
              ! alloc, mut
              return new Money(a.Cents + b.Cents)
            op implicit (long:cents) → Money
              ! alloc, mut
              return new Money(cents)
        """;

    private const string Bag = """
        module Indexers
          class Bag
            field int[]:_items private = new int[3]
            this[int:i] → int
              get
                return _items[i]
              set
                set _items[i] value
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CountedOperatorsExecuteOnTheClr(bool roundtrip)
    {
        var source = roundtrip ? new CalorEmitter().Emit(Parse(Money)) : Money;
        Assert.DoesNotContain('§', source);
        Assert.Contains("op + (Money:a, Money:b) → Money", source);
        var result = Program.Compile(source);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.Equal(42, Execute(result.GeneratedCode, AddMoney));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CountedIndexerLoadsAndStoresExecuteOnTheClr(bool roundtrip)
    {
        var source = roundtrip ? new CalorEmitter().Emit(Parse(Bag)) : Bag;
        Assert.DoesNotContain('§', source);
        Assert.Contains("this[int:i] → int", source);
        var result = Program.Compile(source);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.Equal(42, Execute(result.GeneratedCode, ReadAndWriteIndexer));
    }

    [Theory]
    [InlineData("public class Bag { private int[] _items = new int[3]; public int this[int i] { get { return _items[i]; } set { _items[i] = value; } } }")]
    [InlineData("public class Bag { private int[] _items = new int[3]; internal int this[int @step] { get { return _items[@step]; } set { _items[@step] = value; } } }")]
    [InlineData("public class Bag { private int[] _items = new int[3]; public int this[int i] { get { return _items[i]; } private set { _items[i] = value; } } }")]
    public void RealConverterPreservesIndexerVisibilityAndClrBehavior(string source)
    {
        var converted = new CSharpToCalorConverter().Convert(source);
        Assert.True(converted.Success, string.Join("\n", converted.Context.Issues));
        Assert.False(converted.CalorSource!.Contains("raw ", StringComparison.Ordinal),
            string.Join("\n", converted.Context.Issues.Select(issue => issue.Message)) + "\n" + converted.CalorSource);
        Assert.DoesNotContain('§', converted.CalorSource!);
        var original = Execute(source, ReadAndWriteIndexer);
        var result = Program.Compile(converted.CalorSource!);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.Equal(original, Execute(result.GeneratedCode, ReadAndWriteIndexer));
        var expected = source.Contains("internal int", StringComparison.Ordinal)
            ? Visibility.Internal : Visibility.Public;
        Assert.Equal(expected, Parse(converted.CalorSource!).Classes.Single().Indexers.Single().Visibility);
        if (source.Contains("private set", StringComparison.Ordinal))
            Assert.Equal(Visibility.Private, Parse(converted.CalorSource!).Classes.Single().Indexers.Single().Setter!.Visibility);
    }

    [Fact]
    public void ThisExpressionStatementsAreNotMistakenForIndexerDeclarations()
    {
        var source = Bag + """

                func Touch () → void
                  !
                  return
                func Exercise () → int
                  !
                  this.Touch()
                  return this[1]
            """;
        foreach (var input in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var result = Program.Compile(input);
            Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
            Assert.Equal(0, Execute(result.GeneratedCode, assembly =>
            {
                var type = assembly.GetType("Bag", throwOnError: true)!;
                return (int)type.GetMethod("Exercise")!.Invoke(Activator.CreateInstance(type), null)!;
            }));
        }
    }

    [Fact]
    public void RealConverterRetainsOperatorsWithoutRawRescue()
    {
        const string source = """
            public class Money
            {
                public long Cents { get; }
                public Money(long cents) { Cents = cents; }
                public static Money operator +(Money a, Money b) { return new Money(a.Cents + b.Cents); }
                public static implicit operator Money(long cents) { return new Money(cents); }
            }
            """;
        var converted = new CSharpToCalorConverter().Convert(source);
        Assert.True(converted.Success, string.Join("\n", converted.Context.Issues));
        Assert.DoesNotContain("raw ", converted.CalorSource);
        Assert.DoesNotContain('§', converted.CalorSource!);
        Assert.Equal(0, converted.InteropPreservationCount);
        Assert.Equal(0, converted.LossySubstitutionCount);
        Assert.Equal(0, converted.DropCount);
        foreach (var candidate in new[] { converted.CalorSource!,
            new CalorEmitter().Emit(Parse(converted.CalorSource!)) })
        {
            var diagnostics = new DiagnosticBag();
            var bound = new Calor.Compiler.Binding.Binder(diagnostics).Bind(Parse(candidate));
            Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
            var members = BoundNodeHelpers.DescendantsAndSelf(bound).OfType<BoundFieldAccessExpression>().ToArray();
            Assert.Equal(2, members.Length);
            Assert.All(members, member =>
            {
                Assert.Equal("Cents", member.FieldName);
                Assert.Equal("LONG", member.Type.DisplayString);
                var property = Assert.Single(member.ResolvedFields);
                Assert.True(property.IsProperty);
                Assert.Equal("Money", property.DeclaringTypeName);
                Assert.IsType<BoundVariableExpression>(member.Target);
            });
            var result = Program.Compile(candidate);
            Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
            Assert.Equal(Execute(source, AddMoney), Execute(result.GeneratedCode, AddMoney));
        }
    }

    [Fact]
    public void InterfaceIndexerPreservesBracketParametersAndAccessors()
    {
        var module = Parse("""
            module Indexers
              interface IBag
                this[int:@step, string:key] → int
                  get
                  set
            """);
        var emitted = new CalorEmitter().Emit(module);
        var indexer = Parse(emitted).Interfaces.Single().Indexers.Single();
        Assert.Equal(new[] { "step", "key" }, indexer.Parameters.Select(parameter => parameter.Name));
        Assert.NotNull(indexer.Getter);
        Assert.NotNull(indexer.Setter);
        var result = Program.Compile(emitted);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Execute(result.GeneratedCode, _ => 0);
    }

    [Theory]
    [InlineData("setter-only", "CS0154")]
    [InlineData("private-getter", "CS0271")]
    [InlineData("private-property", "CS0122")]
    [InlineData("static-property", "CS0176")]
    [InlineData("conditional-private-getter", "CS0271")]
    [InlineData("get-only", null)]
    [InlineData("generic-get-only", null)]
    [InlineData("private-setter", null)]
    public void ForeignPropertyRead_RequiresAnAccessibleGetterForConstructorAuthority(
        string kind, string? expectedCSharpError)
    {
        var (declaration, ownerType, csharpDeclaration) = kind switch
        {
            "setter-only" => (
                "class Owner\n    property long:Value public\n      set\n        return",
                "Owner", "class Owner { public long Value { set { } } }"),
            "private-getter" => (
                "class Owner\n    property long:Value public\n      get private\n        return 7\n      set\n        return",
                "Owner", "class Owner { public long Value { private get { return 7; } set { } } }"),
            "private-property" => (
                "class Owner\n    property long:Value private\n      get\n        return 7",
                "Owner", "class Owner { private long Value { get { return 7; } } }"),
            "static-property" => (
                "class Owner\n    property long:Value public static\n      get\n        return 7",
                "Owner", "class Owner { public static long Value { get { return 7; } } }"),
            "conditional-private-getter" => (
                "class Owner\n    pp READABLE\n      property long:Value public\n        get\n          return 7\n    pp else\n      property long:Value public\n        get private\n          return 7\n        set\n          return",
                "Owner", "class Owner {\n#if READABLE\npublic long Value { get { return 7; } }\n#else\npublic long Value { private get { return 7; } set { } }\n#endif\n}"),
            "get-only" => (
                "class Owner\n    property long:Value public\n      get\n        return 7",
                "Owner", "class Owner { public long Value { get { return 7; } } }"),
            "generic-get-only" => (
                "class Owner<T>\n    property T:Value public\n      get\n    ctor (T:value)\n      set Value value",
                "Owner<long>", "class Owner<T> { public T Value { get; } public Owner(T value) { Value = value; } }"),
            "private-setter" => (
                "class Owner\n    property long:Value public\n      get\n        return 7\n      set private\n        return",
                "Owner", "class Owner { public long Value { get { return 7; } private set { } } }"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var source = $$"""
            module PropertyReadAuthority
              {{declaration}}
              class Sink
                property long:Observed public
                  get
                ctor (long:value)
                  set Observed value
              func Read public ({{ownerType}}:owner) → Sink
                ! alloc
                return new Sink(owner . Value)
            """;
        var oracle = $$"""
            public {{csharpDeclaration}}
            public class Sink { public long Observed { get; } public Sink(long value) { Observed = value; } }
            public static class Reader { public static Sink Read({{ownerType}} owner) { return new Sink(owner.Value); } }
            """;
        var oracleCompilation = CSharpCompilation.Create("PropertyReadOracle",
            [CSharpSyntaxTree.ParseText(oracle)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var oracleErrors = oracleCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToArray();
        if (expectedCSharpError != null)
            Assert.Equal(expectedCSharpError, Assert.Single(oracleErrors).Id);
        else
            Assert.Empty(oracleErrors);

        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var module = Parse(candidate);
            var creationNode = Assert.IsType<NewExpressionNode>(
                Assert.IsType<ReturnStatementNode>(Assert.Single(module.Functions).Body[0]).Expression);
            var memberNode = Assert.IsType<FieldAccessNode>(Assert.Single(creationNode.Arguments));
            Assert.Equal("owner", Assert.IsType<ReferenceNode>(memberNode.Target).Name);
            var diagnostics = new DiagnosticBag();
            var bound = new Calor.Compiler.Binding.Binder(diagnostics).Bind(module);
            Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
            var creation = Assert.Single(BoundNodeHelpers.DescendantsAndSelf(bound).OfType<BoundNewExpression>());
            var member = Assert.IsType<BoundFieldAccessExpression>(Assert.Single(creation.Arguments));
            var receiver = Assert.IsType<BoundVariableExpression>(member.Target);
            var read = Assert.Single(bound.Functions.Where(function => function.Symbol.Name == "Read"));
            Assert.Same(Assert.Single(read.Symbol.Parameters), receiver.Variable);
            Assert.Equal("Value", member.FieldName);
            if (expectedCSharpError != null)
            {
                Assert.Equal("OBJECT", member.Type.DisplayString);
                Assert.Empty(member.ResolvedFields);
                Assert.Null(member.ResolvedField);
                Assert.Empty(creation.ResolvedConstructors);
                Assert.Null(creation.ResolvedConstructor);
                var compiled = Program.Compile(candidate);
                Assert.True(compiled.HasErrors);
                var error = Assert.Single(compiled.Diagnostics.Where(diagnostic => diagnostic.IsError));
                Assert.Equal(DiagnosticCode.CodeGenCompilationError, error.Code);
                Assert.Contains($"({expectedCSharpError})", error.Message);
            }
            else
            {
                Assert.Equal("LONG", member.Type.DisplayString);
                Assert.True(Assert.Single(member.ResolvedFields).IsProperty);
                Assert.Same(Assert.Single(creation.ResolvedConstructors), creation.ResolvedConstructor);
                Assert.Equal("LONG", TypeIdentity.Canonicalize(
                    Assert.Single(creation.ResolvedConstructor!.Parameters).TypeName));
                var generated = new CSharpEmitter().Emit(module);
                Assert.Equal(7, Execute(oracle, ReadProperty));
                Assert.Equal(Execute(oracle, ReadProperty), Execute(generated, ReadProperty));
                // This generic control proves binding and emission, not closed-generic getter effect closure.
                if (kind != "generic-get-only")
                {
                    var compiled = Program.Compile(candidate);
                    Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
                    Assert.Equal(7, Execute(compiled.GeneratedCode, ReadProperty));
                }
            }
        }

        long ReadProperty(Assembly assembly)
        {
            var owner = kind == "generic-get-only"
                ? Activator.CreateInstance(assembly.GetType("Owner`1", throwOnError: true)!.MakeGenericType(typeof(long)), 7L)
                : Activator.CreateInstance(assembly.GetType("Owner", throwOnError: true)!);
            var read = assembly.GetTypes().SelectMany(type => type.GetMethods()).Single(method => method.Name == "Read");
            var sink = read.Invoke(null, [owner])!;
            return (long)sink.GetType().GetProperty("Observed")!.GetValue(sink)!;
        }
    }

    [Theory]
    [InlineData("protected", "Owner", "Derived", false)]
    [InlineData("protected", "Derived", "Derived", true)]
    [InlineData("private protected", "Owner", "Derived", false)]
    [InlineData("private protected", "Derived", "Derived", true)]
    [InlineData("private", "Owner", "Owner", true)]
    public void NamedInstanceGetter_RespectsProtectedQualifierAndPrivateContext(
        string visibility, string receiverType, string contextType, bool valid)
    {
        var inheritedGetter = visibility == "private protected";
        var readMethod = $$"""
            func Read public ({{receiverType}}:other) → Sink
              ! alloc
              return new Sink(other . Value)
            """;
        var body = "    " + readMethod.Replace("\n", "\n    ");
        var source = $$"""
            module QualifierAuthority
              class Owner
                property long:Value {{(inheritedGetter ? visibility : "public")}}
                  get {{(inheritedGetter ? "" : visibility)}}
                    return 7
                  set
                    return
            {{(contextType == "Owner" ? body : "")}}
              class Derived
                extends Owner
            {{(contextType == "Derived" ? body : "")}}
              class Sink
                property long:Observed public
                  get
                ctor (long:value)
                  set Observed value
            """;
        var csharpRead = $"public Sink Read({receiverType} other) {{ return new Sink(other.Value); }}";
        var oracle = $$"""
            public class Owner {
              {{(inheritedGetter ? visibility : "public")}} long Value {
                {{(inheritedGetter ? "" : visibility)}} get { return 7; } set { }
              }
              {{(contextType == "Owner" ? csharpRead : "")}}
            }
            public class Derived : Owner {
              {{(contextType == "Derived" ? csharpRead : "")}}
            }
            public class Sink { public long Observed { get; } public Sink(long value) { Observed = value; } }
            """;
        var compilation = CSharpCompilation.Create("QualifierOracle", [CSharpSyntaxTree.ParseText(oracle)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToArray();
        if (valid)
            Assert.Empty(errors);
        else
            Assert.Equal("CS1540", Assert.Single(errors).Id);

        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var module = Parse(candidate);
            var property = Assert.Single(module.Classes.Single(cls => cls.Name == "Owner").Properties);
            var expectedVisibility = visibility switch
            {
                "protected" => Visibility.Protected,
                "private protected" => Visibility.PrivateProtected,
                "private" => Visibility.Private,
                _ => throw new ArgumentOutOfRangeException(nameof(visibility)),
            };
            Assert.Equal(expectedVisibility, property.Getter!.Visibility ?? property.Visibility);
            Assert.Equal(inheritedGetter, property.Getter.Visibility == null);
            var method = Assert.Single(module.Classes.Single(cls => cls.Name == contextType).Methods);
            var creationNode = Assert.IsType<NewExpressionNode>(
                Assert.IsType<ReturnStatementNode>(Assert.Single(method.Body)).Expression);
            var memberNode = Assert.IsType<FieldAccessNode>(Assert.Single(creationNode.Arguments));
            Assert.Equal("other", Assert.IsType<ReferenceNode>(memberNode.Target).Name);
            var diagnostics = new DiagnosticBag();
            var bound = new Calor.Compiler.Binding.Binder(diagnostics).Bind(module);
            Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
            var creation = Assert.Single(BoundNodeHelpers.DescendantsAndSelf(bound).OfType<BoundNewExpression>());
            var member = Assert.IsType<BoundFieldAccessExpression>(Assert.Single(creation.Arguments));
            var receiver = Assert.IsType<BoundVariableExpression>(member.Target);
            var read = Assert.Single(bound.Functions.Where(function => function.Symbol.Name == $"{contextType}.Read"));
            Assert.Same(Assert.Single(read.Symbol.Parameters), receiver.Variable);
            Assert.Equal(receiverType, receiver.Variable.TypeName);
            var compiled = Program.Compile(candidate);
            if (valid)
            {
                Assert.Equal("LONG", TypeIdentity.Canonicalize(member.Type.DisplayString));
                var selected = Assert.Single(member.ResolvedFields);
                Assert.True(selected.IsProperty);
                Assert.Equal("Owner", selected.DeclaringTypeName);
                Assert.Same(selected, member.ResolvedField);
                Assert.Same(Assert.Single(creation.ResolvedConstructors), creation.ResolvedConstructor);
                Assert.Equal("LONG", TypeIdentity.Canonicalize(
                    Assert.Single(creation.ResolvedConstructor!.Parameters).TypeName));
                Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
                Assert.Equal(7, Execute(oracle, ReadGetter));
                Assert.Equal(Execute(oracle, ReadGetter), Execute(compiled.GeneratedCode, ReadGetter));
            }
            else
            {
                Assert.Equal("OBJECT", member.Type.DisplayString);
                Assert.Empty(member.ResolvedFields);
                Assert.Null(member.ResolvedField);
                Assert.Empty(creation.ResolvedConstructors);
                Assert.Null(creation.ResolvedConstructor);
                var error = Assert.Single(compiled.Diagnostics.Where(diagnostic => diagnostic.IsError));
                Assert.Equal(DiagnosticCode.CodeGenCompilationError, error.Code);
                Assert.Contains("(CS1540)", error.Message);
            }
        }

        long ReadGetter(Assembly assembly)
        {
            var caller = assembly.GetType(contextType, throwOnError: true)!;
            var receiver = Activator.CreateInstance(assembly.GetType(receiverType, throwOnError: true)!);
            var sink = caller.GetMethod("Read")!.Invoke(Activator.CreateInstance(caller), [receiver])!;
            return (long)sink.GetType().GetProperty("Observed")!.GetValue(sink)!;
        }
    }

    [Theory]
    [InlineData("this(int:i) → int")]
    [InlineData("this[int:i]")]
    [InlineData("this[] → int")]
    [InlineData("this[int:i] → int")]
    [InlineData("op + (C:a, C:b)")]
    public void MalformedRetainedHeadersAreDiagnosed(string header)
    {
        var diagnostics = new DiagnosticBag();
        _ = new Parser(new Lexer($"module Bad\n  class C\n    {header}", diagnostics)
            .TokenizeAllForParser(), diagnostics).Parse();
        Assert.True(diagnostics.HasErrors);
    }

    private static long ReadAndWriteIndexer(Assembly assembly)
    {
        var type = assembly.GetType("Bag", throwOnError: true)!;
        var instance = Activator.CreateInstance(type);
        var indexer = type.GetProperty("Item", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
        indexer.SetValue(instance, 42, [1]);
        return (int)indexer.GetValue(instance, [1])!;
    }

    private static long AddMoney(Assembly assembly)
    {
        var type = assembly.GetType("Money", throwOnError: true)!;
        var a = Activator.CreateInstance(type, 17L);
        var b = type.GetMethod("op_Implicit")!.Invoke(null, [25L]);
        var sum = type.GetMethod("op_Addition")!.Invoke(null, [a, b]);
        return (long)type.GetProperty("Cents")!.GetValue(sum)!;
    }

    private static long Execute(string source, Func<Assembly, long> observe)
    {
        var compilation = CSharpCompilation.Create("RetainedCapabilities",
            [CSharpSyntaxTree.ParseText(source)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("RetainedCapabilities", isCollectible: true);
        try { return observe(context.LoadFromStream(stream)); }
        finally { context.Unload(); }
    }

    private static string[] OperatorCandidates(string source, bool missingRow)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        if (missingRow)
            Assert.Equal(DiagnosticCode.MissingBoundaryEffectRow, Assert.Single(diagnostics.Errors).Code);
        else
            Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        return [source, new CalorEmitter().Emit(module)];
    }

    private static ModuleNode Parse(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        return module;
    }
}
