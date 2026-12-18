using System.Reflection;
using System.Text;
using System.Text.Json;
using Calor.Compiler.Analysis;
using Calor.Compiler.Analysis.Dataflow;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Effects.Manifests;
using Calor.Compiler.Formatting;
using Calor.Compiler.Migration;
using Calor.Compiler.Mcp.Tools;
using Calor.Compiler.Parsing;
using Calor.Compiler.Reporting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Calor.Compiler.Tests;

public sealed class CanonicalControlFlowTests
{
    [Fact]
    public void InvariantIdentifierPositions_PreClauseGrammar()
    {
        var module = Parse("""
            module @invariant
              enum Names
                invariant
              class @invariant
                field int:@invariant public
                property int:@invariant public
                  get
                func @invariant public (int:@invariant) → int
                  !
                  return this.@invariant
              func @invariant (int:@invariant) → int
                !
                return @invariant
              class Box<T>
                where T: A.invariant
                field invariant:Value
              func Probe (invariant:x, A.invariant:y, List<invariant>:z) → invariant
                !
                let bool:matches = x is invariant
                let bool:other = x is Names.invariant
                let name = nameof(invariant)
                let item = x.invariant
                let value = x.invariant()
                var int:@invariant = 0
                set @invariant @invariant + 1
                while true
                  @invariant(1)
                  break
                do
                  @invariant (2)
                while false
                for @invariant from 0 to 1
                  x.@invariant(@invariant)
                for @invariant = 0; @invariant < 1; @invariant = @invariant + 1
                  @invariant(3)
                each @invariant in z
                  invariant.Run()
                  @invariant(4)
                each key, @invariant in z
                  @invariant(5)
                return new invariant()
            """);
        var loop = Assert.Single(module.Functions.Last().Body.OfType<WhileStatementNode>());
        Assert.IsType<ExpressionStatementNode>(loop.Body[0]);
    }

    [Theory]
    [InlineData("while n < 1", "n == 0", "")]
    [InlineData("do", "n == 0", "\n    while false")]
    [InlineData("for i from 0 to 0", "i == 0", "")]
    [InlineData("for i = 0; i < 1; i = i + 1", "i == 0", "")]
    [InlineData("each item in items", "n == 0", "")]
    [InlineData("each key, value in pairs", "n == 0", "")]
    public void LoopInvariants_RoundTripAndGuardEntryAndContinue(string header, string condition, string tail)
    {
        var source = $$"""
            module Loops
              func Probe public (bool:valid, int[]:items, Dictionary<int,int>:pairs) → int
                !
                var int:n = 0
                {{header}}
                  invariant  valid
                  invariant {{condition}}
                  set n n + 1
                  continue{{tail}}
                return n
            """;
        var formatted = new CalorFormatter().FormatSource(source, "loops.calr");
        Assert.True(formatted.Success, string.Join("\n", formatted.Errors));
        Assert.False(formatted.UsedConservativeFallback, formatted.ConservativeFallbackReason);
        var canonical = new CalorEmitter().Emit(Parse(formatted.Formatted));
        var module = Parse(canonical);
        var loop = Assert.Single(module.Functions.Single().Body.OfType<LoopStatementNode>());
        Assert.Equal(2, loop.Invariants.Count);
        Assert.Equal(2, loop.Body.Count);
        var diagnostics = new DiagnosticBag();
        var bound = new Calor.Compiler.Binding.Binder(diagnostics).Bind(module);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Errors));
        var boundLoop = Assert.Single(bound.Functions.Single().Body.OfType<BoundLoopStatement>());
        Assert.Equal(2, boundLoop.Invariants.Count);
        var graph = ControlFlowGraph.Build(bound.Functions.Single());
        graph.Validate();
        var evaluations = graph.Blocks.SelectMany(b => b.SyntheticOperations).Select(op => op.Expression);
        foreach (var clause in boundLoop.Invariants)
            Assert.Equal(boundLoop is BoundDoWhileStatement or BoundForeachStatement ? 2 : 1,
                evaluations.Count(e => ReferenceEquals(e, clause)));

        foreach (var mode in new[] { ContractMode.Debug, ContractMode.Release, ContractMode.Off })
        {
            var options = new CompilationOptions
            {
                ContractMode = mode, EnableTypeChecking = true, VerifyContracts = true, StatusWriter = TextWriter.Null
            };
            var result = Program.Compile(canonical, "loops.calr", options);
            Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors) + "\n" + canonical);
            var verification = Assert.Single(options.VerificationResults!.Functions);
            Assert.Equal(2, verification.LoopInvariantResults.Count);
            Assert.All(verification.LoopInvariantResults, clause =>
                Assert.Equal(Verification.Z3.ContractVerificationStatus.Unsupported, clause.Status));
            Assert.Equal(2, options.VerificationResults.GetSummary().Unsupported);
            var probe = Load(result.GeneratedCode).GetMethod("Probe")!;
            object? Run(bool valid) => probe.Invoke(null, [valid, new[] { 1 }, new Dictionary<int, int> { [1] = 2 }]);
            void Violation(bool valid)
            {
                var error = Assert.Throws<TargetInvocationException>(() => Run(valid));
                Assert.Equal(Calor.Runtime.ContractKind.Invariant,
                    Assert.IsType<Calor.Runtime.ContractViolationException>(error.InnerException).Kind);
            }
            if (mode == ContractMode.Off)
                Assert.Equal(1, Run(false));
            else
                Violation(false);
            if (mode == ContractMode.Debug)
                Violation(true);
            else
                Assert.Equal(1, Run(true));
        }
    }

    [Fact]
    public void LoopInvariants_KeepPatternScopesAndReachableBackEdges()
    {
        const string source = """
            module Loops
              func Probe public (object:value, bool:stop) → int
                !
                var int:count = 0
                while count < 1
                  invariant value is int n
                  set count count + 1
                while stop
                  invariant true
                  break
                for i = 0; value is int n && i < n; i = n
                  invariant true
                  set count count + 1
                  continue
                return count
            """;
        var result = Program.Compile(source, "loops.calr", new CompilationOptions { StatusWriter = TextWriter.Null });
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
        var assembly = LoadAssembly(result.GeneratedCode, rejectUnreachable: true);
        var probe = assembly.GetTypes().Single(t => t.GetMethod("Probe") != null).GetMethod("Probe")!;
        Assert.Equal(2, probe.Invoke(null, [3, true]));
    }

    [Fact]
    public void LoopInvariants_CountedVariableShadowsModuleFunction()
    {
        const string source = """
            module Loops
              func i public () → int
                !
                return 0
              class Holder
                func Probe public () → void
                  !
                  for i from 0 to 1
                    invariant i >= 0
                    continue
            """;
        foreach (var mode in new[] { ContractMode.Debug, ContractMode.Release })
        {
            var result = Program.Compile(source, "loops.calr",
                new CompilationOptions { ContractMode = mode, StatusWriter = TextWriter.Null });
            Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
            LoadAssembly(result.GeneratedCode);
        }
    }

    [Fact]
    public void LoopInvariants_ClausePatternShadowsFieldAndIterator()
    {
        const string source = """
            module Loops
              class Holder
                field bool:ready public
                func Probe public (int[]:items, object:value) → void
                  !
                  each item in items
                    invariant value is bool item && nameof(item) == "item"
                    continue
                  each ready in items
                    invariant value is bool ready && ready
                    continue
            """;
        foreach (var mode in new[] { ContractMode.Debug, ContractMode.Release })
        {
            var result = Program.Compile(source, "loops.calr",
                new CompilationOptions { ContractMode = mode, StatusWriter = TextWriter.Null });
            Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
            var holder = Load(result.GeneratedCode);
            var instance = Activator.CreateInstance(holder);
            var probe = holder.GetMethod("Probe")!;
            probe.Invoke(instance, [new[] { 1 }, true]);
            holder.GetField("ready")!.SetValue(instance, true);
            var failure = Assert.Throws<TargetInvocationException>(() => probe.Invoke(instance, [new[] { 1 }, false]));
            Assert.IsType<Calor.Runtime.ContractViolationException>(failure.InnerException);
        }
    }

    [Fact]
    public void LoopInvariants_BackEdgeDoesNotInvokeShadowingDelegate()
    {
        const string source = """
            module Loops
              func ready public () → bool
                !
                return true
              class Holder
                func Probe public (System.Func<bool>[]:items) → void
                  !
                  each ready in items
                    invariant ready()
                    continue
            """;
        var result = Program.Compile(source, "loops.calr", new CompilationOptions { StatusWriter = TextWriter.Null });
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
        var holder = Load(result.GeneratedCode);
        holder.GetMethod("Probe")!.Invoke(Activator.CreateInstance(holder), [new Func<bool>[] { () => false }]);
    }

    [Theory]
    [InlineData("class Holder\n    field bool:ready public")]
    [InlineData("class Parent\n    field bool:ready public static\n  class Holder\n    extends Parent")]
    public void LoopInvariants_BackEdgesReadTheSameFieldAsEntry(string declaration)
    {
        var source = $$"""
            module Loops
              {{declaration}}
                func Probe public (int[]:items, Dictionary<int,int>:pairs, object:value) → void
                  !
                  each int:ready in items
                    invariant ready
                    continue
                  each key, ready in pairs
                    invariant ready
                    continue
                  for i = 0; value is int ready && i < ready; i = ready
                    invariant ready
                    continue
                  while value is int ready
                    invariant ready
                    set value null
            """;
        var result = Program.Compile(source, "loops.calr", new CompilationOptions { StatusWriter = TextWriter.Null });
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
        LoadAssembly(result.GeneratedCode);
    }

    [Fact]
    public void LoopInvariants_InlineLambdasHaveDistinctOwners()
    {
        var report = ObserveLoopInvariants("""
            module Loops
              func Main public () → void
                ! mut
                let System.Action:first ! mut = () =>
                  while false
                    invariant true
                    break
                let System.Action:second ! mut = () =>
                  while false
                    invariant true
                    break
                first()
                second()
            """);
        Assert.Empty(report.ObservationErrors);
        Assert.Equal(2, report.Sites.Select(s => s.FunctionId).Distinct().Count());
        Assert.All(report.Sites, site =>
        {
            Assert.Equal("unsupported", site.Status);
            Assert.Equal("emitted", site.Guard);
        });
    }

    [Fact]
    public void LoopInvariants_AreObservedAtTheirActualUnsupportedGuardSites()
    {
        const string source = """
            module Loops
              func Probe public (int:n) → int
                !
                while n > 0
                  invariant n >= 0
                  set n n - 1
                return n
            """;
        var report = ObserveLoopInvariants(source);
        Assert.Empty(report.ObservationErrors);
        var site = Assert.Single(report.Sites);
        Assert.Equal("LoopInvariant", site.Kind);
        Assert.Equal("unsupported", site.Status);
        Assert.Equal("emitted", site.Guard);
        Assert.Equal(source.IndexOf("invariant", StringComparison.Ordinal), site.Start);
        Assert.Contains("Unsupported loop shape", site.Reason);
    }

    [Theory]
    [InlineData("class Holder\n    ctor ()", 6, "")]
    [InlineData("class Holder\n    property int:Value public\n      get", 8, "\n        return 0")]
    [InlineData("class Holder\n    func Probe public () → void\n      !", 6, "")]
    [InlineData("class Holder\n    property int:Value public\n      get\n        return 0\n      set", 8, "")]
    [InlineData("func Main public () → void\n    ! mut\n    let System.Action:call ! mut = () =>", 6, "\n    call()")]
    [InlineData("class Holder\n    event System.Action:Changed public\n      add", 8, "\n      remove\n        return")]
    public void LoopInvariants_InNestedCallablesHaveTheirOwnUnsupportedObservation(
        string prefix, int indentation, string suffix)
    {
        var indent = new string(' ', indentation);
        var body = "var int:n = 1\nwhile n > 0\n  invariant n >= 0\n  set n n - 1";
        var source = "module Loops\n  " + prefix + "\n" + indent
            + body.Replace("\n", "\n" + indent, StringComparison.Ordinal) + suffix;
        var report = ObserveLoopInvariants(source);
        Assert.Empty(report.ObservationErrors);
        var site = Assert.Single(report.Sites);
        Assert.Equal("LoopInvariant", site.Kind);
        Assert.Equal("unsupported", site.Status);
        Assert.Equal("emitted", site.Guard);
        Assert.Single(report.Declarations!, declaration => declaration.Id == site.FunctionId);
    }

    [Theory]
    [InlineData(ContractMode.Release, "emitted")]
    [InlineData(ContractMode.Off, "none")]
    public void LoopInvariants_ObservationsRespectEntryOnlyAndOffModes(ContractMode mode, string guard)
    {
        var report = ObserveLoopInvariants("""
            module Loops
              func Probe public (int:n) → int
                !
                while n > 0
                  invariant n >= 0
                  invariant n < 10
                  set n n - 1
                return n
            """, mode);
        Assert.Empty(report.ObservationErrors);
        Assert.Equal(2, report.Sites.Count);
        Assert.All(report.Sites, site =>
        {
            Assert.Equal("unsupported", site.Status);
            Assert.Equal(guard, site.Guard);
        });
    }

    private static ProofFile ObserveLoopInvariants(string source, ContractMode mode = ContractMode.Debug)
    {
        var loader = new ManifestLoader();
        var options = new CompilationOptions
        {
            ContractMode = mode, VerifyContracts = true, VerifyRefinements = true, StatusWriter = TextWriter.Null,
            Context = new CompilationContext { SharedEffectResolver = new EffectResolver(loader) }
        };
        var result = Program.Compile(source, "loops.calr", options);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors) + "\n" + source);
        LoadAssembly(result.GeneratedCode);
        var forced = Program.Compile(source, "loops.calr", new CompilationOptions
        {
            ContractMode = mode, VerifyContracts = true, VerifyRefinements = true,
            ElideProvenGuards = false, StatusWriter = TextWriter.Null
        });
        Assert.False(forced.HasErrors, string.Join("\n", forced.Diagnostics.Errors));
        var input = new ProofInput("loops.calr", "loops.calr", "", "", "", "");
        return ProofObservations.Read(input, Encoding.UTF8.GetByteCount(source), source,
            options, result, loader, forced.GeneratedCode);
    }

    [Fact]
    public async Task LoopInvariants_McpReportsAnUnsupportedInvariantOnlyClaim()
    {
        const string source = """
            module Loops
              func Probe public (int:n) → int
                !
                while n > 0
                  invariant n >= 0
                  set n n - 1
                return n
            """;
        var result = await new VerifyTool().ExecuteAsync(JsonSerializer.SerializeToElement(new { source }));
        using var json = JsonDocument.Parse(result.Content[0].Text!);
        Assert.Equal(1, json.RootElement.GetProperty("summary").GetProperty("unsupported").GetInt32());
        var function = Assert.Single(json.RootElement.GetProperty("functions").EnumerateArray());
        var contract = Assert.Single(function.GetProperty("contracts").EnumerateArray());
        Assert.Equal("loop-invariant", contract.GetProperty("type").GetString());
        Assert.Equal("unsupported", contract.GetProperty("status").GetString());
    }

    [Fact]
    public void LoopInvariants_RunOncePerBackEdgeAfterFinallyAndNotOnBreak()
    {
        const string source = """
            module Loops
              func Check private (int[]:checks, int:n) → bool
                set checks[0] checks[0] + 1
                return n % 2 == 0
              func Probe public (int[]:checks) → int
                ! mut
                var int:n = 0
                while n < 6
                  invariant Check(checks, n)
                  try
                    set n n + 1
                    if n == 1
                      continue
                    if n == 5
                      break
                  finally
                    set n n + 1
                return checks[0]
            """;
        foreach (var (mode, count) in new[] { (ContractMode.Debug, 3), (ContractMode.Release, 1), (ContractMode.Off, 0) })
        {
            var result = Program.Compile(source, "loops.calr", new CompilationOptions
            {
                ContractMode = mode, EnforceEffects = true, StatusWriter = TextWriter.Null
            });
            Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
            Assert.Equal(count, Load(result.GeneratedCode).GetMethod("Probe")!.Invoke(null, [new int[1]]));
        }
    }

    [Fact]
    public void LoopInvariants_ChargeEffectsOfConditionCalls()
    {
        var result = Program.Compile("""
            module Loops
              func Check private () → bool
                System.Console.WriteLine("checking")
                return true
              func Probe public () → void
                !
                while false
                  invariant Check()
                  break
            """, "loops.calr", new CompilationOptions { EnforceEffects = true, StatusWriter = TextWriter.Null });
        Assert.Contains(result.Diagnostics.Errors, d => d.Code == DiagnosticCode.ForbiddenEffect
            && d.Message.Contains("cw", StringComparison.Ordinal));
    }

    [Fact]
    public void LoopInvariants_CheckBeforeFirstTestAndAfterNormalIterationWithoutProof()
    {
        const string source = """
            module Loops
              func Probe public (int:start) → int
                !
                => result >= 0
                var int:n = start
                while n < 1
                  invariant n == 0
                  for i from 1 to 2
                    continue
                  set n n + 1
                return n
            """;
        var options = new CompilationOptions { VerifyContracts = true, StatusWriter = TextWriter.Null };
        var result = Program.Compile(source, "loops.calr", options);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors));
        var function = Assert.Single(options.VerificationResults!.Functions);
        Assert.Equal(Verification.Z3.ContractVerificationStatus.Unsupported,
            Assert.Single(function.PostconditionResults).Status);
        var probe = Load(result.GeneratedCode).GetMethod("Probe")!;
        foreach (var start in new[] { 0, 1 })
        {
            var error = Assert.Throws<TargetInvocationException>(() => probe.Invoke(null, [start]));
            Assert.Equal(Calor.Runtime.ContractKind.Invariant,
                Assert.IsType<Calor.Runtime.ContractViolationException>(error.InnerException).Kind);
        }
    }

    [Theory]
    [InlineData("break\n      invariant true")]
    [InlineData("invariant true invariant true\n      break")]
    [InlineData("invariant\n      break")]
    [InlineData("invariant true\n        invariant true\n      break")]
    [InlineData("invariant 42\n      break")]
    [InlineData("invariant missing == 1\n      break")]
    public void LoopInvariants_RejectInvalidPlacementOrCondition(string body)
    {
        var source = $"module Loops\n  func Probe () → void\n    !\n    while true\n      {body}";
        var result = Program.Compile(source, "loops.calr", new CompilationOptions
        {
            EnableTypeChecking = true, StatusWriter = TextWriter.Null
        });
        Assert.True(result.HasErrors, body);
    }

    [Theory]
    [InlineData("int", "7", "7")]
    [InlineData("long", "7", "7")]
    [InlineData("string", "\"seven\"", "seven")]
    [InlineData("int[]", "new int[1]", "System.Int32[]")]
    [InlineData("object", "new object()", "System.Object")]
    public void SourceStaticFieldRead_UsesSelectedDeclarationAcrossNativeRoundTrip(
        string type, string initializer, string expected)
    {
        var source = $$"""
            module StaticRead
              class Holder
                field {{type}}:Value public static = {{initializer}}
              class Sink
                property {{type}}:Observed public
                  get
                ctor ({{type}}:value)
                  set Observed value
              func Probe public () → Sink
                ! alloc
                return new Sink(Holder . Value)
            """;
        var oracle = $$"""
            public class Holder { public static {{type}} Value = {{initializer}}; }
            public class Sink { public {{type}} Observed { get; } public Sink({{type}} value) { Observed = value; } }
            public static class Reader { public static Sink Probe() { return new Sink(Holder.Value); } }
            """;
        Assert.Equal(expected, Observe(Load(oracle)));
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var module = Parse(candidate);
            var creationNode = Assert.IsType<NewExpressionNode>(
                Assert.IsType<ReturnStatementNode>(Assert.Single(module.Functions).Body[0]).Expression);
            var memberNode = Assert.IsType<FieldAccessNode>(Assert.Single(creationNode.Arguments));
            Assert.Equal("Holder", Assert.IsType<ReferenceNode>(memberNode.Target).Name);
            var diagnostics = new DiagnosticBag();
            var binder = new Calor.Compiler.Binding.Binder(diagnostics);
            var bound = binder.Bind(module);
            Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
            var creation = Assert.IsType<BoundNewExpression>(
                Assert.IsType<BoundReturnStatement>(bound.Functions.Single(function => function.Symbol.Name == "Probe").Body[0]).Expression);
            var member = Assert.IsType<BoundFieldAccessExpression>(Assert.Single(creation.Arguments));
            Assert.Same(memberNode, Assert.Single(binder.BoundSourceStaticFieldReads).Key);
            Assert.Same(member, Assert.Single(binder.BoundSourceStaticFieldReads).Value);
            Assert.Empty(binder.BoundSourceEnumConstants);
            var field = Assert.Single(member.ResolvedFields);
            Assert.Same(field, member.ResolvedField);
            Assert.True(field.IsField && field.IsStatic);
            Assert.False(field.IsProperty);
            Assert.Null(field.ConditionalAlternative);
            var receiver = Assert.IsType<BoundTypeReferenceExpression>(member.Target);
            Assert.Equal("Holder", receiver.ResolvedType!.QualifiedName);
            Assert.Same(receiver.ResolvedType,
                Assert.IsType<Calor.Compiler.Binding.BoundTypes.NominalBoundType>(receiver.Type).Declaration);
            Assert.Same(module.Classes.Single(declaration => declaration.Name == "Holder"), member.SourceStaticFieldOwner);
            Assert.Same(Assert.Single(creation.ResolvedConstructors), creation.ResolvedConstructor);
            Assert.Equal(TypeIdentity.Canonicalize(type),
                TypeIdentity.Canonicalize(Assert.Single(creation.ResolvedConstructor!.Parameters).TypeName));
            Assert.Equal(expected, Observe(Load(Compile(candidate).GeneratedCode)));
        }

        static string? Observe(Type reader)
        {
            var sink = reader.GetMethod("Probe")!.Invoke(null, null)!;
            return Convert.ToString(sink.GetType().GetProperty("Observed")!.GetValue(sink),
                System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    [Theory]
    [InlineData("private-field", "CS0122")]
    [InlineData("instance-field", "CS0120")]
    [InlineData("static-property", null)]
    [InlineData("value-shadow", "CS0176")]
    [InlineData("unknown-receiver", "CS0103")]
    [InlineData("wrong-arity", "CS0305")]
    [InlineData("conditional-pair", null)]
    [InlineData("conditional-access", "CS0122")]
    [InlineData("conditional-single", "CS0117")]
    public void SourceStaticFieldRead_DoesNotManufactureSelectedTypingAuthority(string kind, string? csharpError)
    {
        var (declaration, parameters, receiver, oracleDeclaration) = kind switch
        {
            "private-field" => ("class Holder\n    field long:Value private static = 7", "", "Holder",
                "public class Holder { private static long Value = 7; }"),
            "instance-field" => ("class Holder\n    field long:Value public = 7", "", "Holder",
                "public class Holder { public long Value = 7; }"),
            "static-property" => ("class Holder\n    property long:Value public static\n      get\n        return 7", "", "Holder",
                "public class Holder { public static long Value { get { return 7; } } }"),
            "value-shadow" => ("class Holder\n    field long:Value public static = 7\n  class Other\n    field long:Value public static = 99",
                "Other:Holder", "Holder", "public class Holder { public static long Value = 7; } public class Other { public static long Value = 99; }"),
            "unknown-receiver" => ("class Holder\n    field long:Value public static = 7", "", "Missing",
                "public class Holder { public static long Value = 7; }"),
            "wrong-arity" => ("class Holder<T>\n    field long:Value public static = 7", "", "Holder",
                "public class Holder<T> { public static long Value = 7; }"),
            "conditional-pair" => ("class Holder\n    pp AVAILABLE\n      field long:Value public static = 7\n    pp else\n      field long:Value public static = 9", "", "Holder",
                "public class Holder {\n#if AVAILABLE\npublic static long Value = 7;\n#else\npublic static long Value = 9;\n#endif\n}"),
            "conditional-access" => ("class Holder\n    pp AVAILABLE\n      field long:Value public static = 7\n    pp else\n      field long:Value private static = 9", "", "Holder",
                "public class Holder {\n#if AVAILABLE\npublic static long Value = 7;\n#else\nprivate static long Value = 9;\n#endif\n}"),
            "conditional-single" => ("class Holder\n    pp AVAILABLE\n      field long:Value public static = 7", "", "Holder",
                "public class Holder {\n#if AVAILABLE\npublic static long Value = 7;\n#endif\n}"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var source = $$"""
            module StaticBoundary
              {{declaration}}
              class Sink
                ctor (long:value)
                  return
              func Probe public ({{parameters}}) → Sink
                ! alloc
                return new Sink({{receiver}} . Value)
            """;
        var oracle = $$"""
            {{oracleDeclaration}}
            public class Sink { public Sink(long value) { } }
            public static class Reader {
                public static Sink Probe({{(parameters.Length == 0 ? "" : "Other Holder")}}) { return new Sink({{receiver}}.Value); }
            }
            """;
        var oracleCompilation = CSharpCompilation.Create("StaticBoundaryOracle",
            [CSharpSyntaxTree.ParseText(oracle)], GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = oracleCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity
            == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToArray();
        if (csharpError is null)
            Assert.Empty(errors);
        else
            Assert.Equal(csharpError, Assert.Single(errors).Id);
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var module = Parse(candidate);
            var node = Assert.IsType<NewExpressionNode>(
                Assert.IsType<ReturnStatementNode>(Assert.Single(module.Functions).Body[0]).Expression);
            var binder = new Calor.Compiler.Binding.Binder(new DiagnosticBag());
            var bound = binder.Bind(module);
            Assert.Empty(binder.BoundSourceStaticFieldReads);
            // The re-emitted `Missing.Value` names neither a value nor a source type, so it
            // reads back as a qualified name (0.30), which binds to nothing.
            if (kind == "unknown-receiver" && candidate != source)
            {
                Assert.Equal("Missing.Value", Assert.IsType<ReferenceNode>(Assert.Single(node.Arguments)).Name);
                Assert.True(Program.Compile(candidate, "static-boundary.calr",
                    new CompilationOptions { EnableTypeChecking = true, EnforceEffects = true, StatusWriter = TextWriter.Null }).HasErrors);
                continue;
            }
            Assert.IsType<FieldAccessNode>(Assert.Single(node.Arguments));
            var creation = Assert.IsType<BoundNewExpression>(
                Assert.IsType<BoundReturnStatement>(bound.Functions.Single(function => function.Symbol.Name == "Probe").Body[0]).Expression);
            var member = Assert.IsType<BoundFieldAccessExpression>(Assert.Single(creation.Arguments));
            if (kind == "conditional-single")
            {
                Assert.NotNull(Assert.Single(member.ResolvedFields).ConditionalAlternative);
                Assert.Single(creation.ResolvedConstructors);
            }
            else
            {
                Assert.Empty(member.ResolvedFields);
                Assert.Empty(creation.ResolvedConstructors);
            }
            if (kind == "value-shadow")
            {
                var target = Assert.IsType<BoundVariableExpression>(member.Target);
                Assert.Same(Assert.Single(bound.Functions.Single(function => function.Symbol.Name == "Probe").Symbol.Parameters), target.Variable);
                Assert.Equal("Other", target.Variable.TypeName);
            }
            var result = Program.Compile(candidate, "static-boundary.calr",
                new CompilationOptions { EnableTypeChecking = true, EnforceEffects = true, StatusWriter = TextWriter.Null });
            Assert.True(result.HasErrors, candidate);
        }
    }

    [Fact]
    public void SourceStaticFieldRead_ClearsSelectedTypingAuthorityWhenBinderIsReused()
    {
        var binder = new Calor.Compiler.Binding.Binder(new DiagnosticBag());
        var module = Parse("""
            module StaticRead
              module Holder
                field int:Value static = 7
              func Probe public () → int
                !
                return Holder . Value
            """);
        binder.Bind(module);
        Assert.Single(binder.BoundSourceStaticFieldReads);
        binder.Bind(Parse("module Empty\n  func Probe public () → int\n    !\n    return 0"));
        Assert.Empty(binder.BoundSourceStaticFieldReads);
    }

    [Fact]
    public void DictionaryForeach_QualifiedNativeParameterPreservesElementTypes()
    {
        const string source = """
            module Pairs
              func Probe public (System.Collections.Generic.Dictionary<string,int>:pairs) → int
                !
                var int:total = 0
                each key, value in pairs
                  let int:count = value
                  set total total + count
                return total
            """;
        foreach (var program in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var type = Load(Compile(program).GeneratedCode);
            Assert.Equal(7, type.GetMethod("Probe")!.Invoke(null,
                [new Dictionary<string, int> { ["a"] = 3, ["b"] = 4 }]));
        }
    }

    [Theory]
    [InlineData("for i from 0 to 3 step 1", "set n n + i", "6")]
    [InlineData("for i from 3 to 0 step -1", "set n n + i", "6")]
    [InlineData("for i from 3 to 0 step 1", "set n n + 1", "0")]
    [InlineData("for i from 0 to 3 step -1", "set n n + 1", "0")]
    [InlineData("for i from 0 to 3 step 0", "set n n + 1", "throws:ArgumentOutOfRangeException")]
    [InlineData("for i from 3 to 0 step 0", "set n n + 1", "throws:ArgumentOutOfRangeException")]
    [InlineData("for i from 2147483646 to 2147483647 step 2", "set n n + 1", "1")]
    [InlineData("for i from -2147483647 to -2147483648 step -2", "set n n + 1", "1")]
    public void SnapshotRange_PreservesDirectionZeroIterationAndOverflow(string header, string body, string expected)
        => AssertObservation($"var int:n = 0\n{header}\n  {body}\nreturn n", expected);

    [Fact]
    public void SnapshotRange_EvaluatesHeaderOnceAndContinueStillSteps()
        => AssertObservation("""
            var int:n = 0
            for i from Start() to Bound() step Step()
              if i == 1
                continue
              set n n + i
            return n
            """, "5:ABS", """
            public static string Trace = "";
            private static int Start() { Trace += "A"; return 0; }
            private static int Bound() { Trace += "B"; return 3; }
            private static int Step() { Trace += "S"; return 1; }
            """);

    [Theory]
    [InlineData("checked", "9223372036854775806", "9223372036854775807", "2")]
    [InlineData("unchecked", "9223372036854775806", "9223372036854775807", "2")]
    [InlineData("checked", "-9223372036854775807", "-9223372036854775807", "-2")]
    [InlineData("unchecked", "-9223372036854775807", "-9223372036854775807", "-2")]
    public void SnapshotRange_TypedLongBinderTerminatesAtOverflowInEitherModulePolicy(
        string overflow, string start, string end, string step)
        => AssertObservation($$"""
            var int:n = 0
            for long:item from {{start}} to {{end}} step {{step}}
              set n n + 1
              if n == 3
                break
            return n
            """, "1", overflow: overflow);

    [Theory]
    [InlineData("for @step from 1 to 3 step 1")]
    [InlineData("for @step = 1; @step <= 3; @step = @step + 1")]
    public void For_KeywordBinderRetainsSemanticNameAndRoundTrips(string header)
        => AssertObservation($"var int:n = 0\n{header}\n  set n n + @step\nreturn n", "6");

    [Fact]
    public void Each_KeywordBinderRetainsSemanticNameAndRoundTrips()
        => AssertObservation("""
            var int:n = 0
            each @while in new int[] {1, 2, 3}
              set n n + @while
            return n
            """, "6", effectCodes: "alloc");

    [Fact]
    public void EachDeconstruction_KeywordBindersRetainSemanticNamesAndRoundTrip()
        => AssertObservation("""
            var int:n = 0
            each @for, @in in Pairs()
              set n n + @for + @in
            return n
            """, "11", """
            public static string Trace = "";
            private static System.Collections.Generic.IEnumerable<(int, int)> Pairs()
            {
                yield return (1, 10);
            }
            """, nativeMethods: """
              func Pairs private () → (int, int)
                yield (1, 10)

            """);

    [Fact]
    public void ReEvaluatedFor_PreservesTestUpdateContinueAndFinalFailingTest()
        => AssertObservation("""
            var int:n = 0
            for i = Start(); i < Bound(); i = Next(i)
              if i == 1
                continue
              set n n + i
            return n
            """, "2:ABSBSBSB", """
            public static string Trace = "";
            private static int Start() { Trace += "A"; return 0; }
            private static int Bound() { Trace += "B"; return 3; }
            private static int Next(int i) { Trace += "S"; return i + 1; }
            """);

    [Fact]
    public void ReEvaluatedFor_BreakDoesNotExecuteUpdateOrTestAgain()
        => AssertObservation("""
            var int:n = 0
            for i = 0; i < Bound(); i = Next(i)
              set n n + 1
              break
            return n
            """, "1:B", """
            public static string Trace = "";
            private static int Bound() { Trace += "B"; return 3; }
            private static int Next(int i) { Trace += "S"; return i + 1; }
            """);

    [Fact]
    public void ReEvaluatedFor_AllowsBodyMutationAndInvocationUpdate()
        => AssertObservation("""
            var int:n = 0
            for i = 0; i < 3; Tick()
              set i i + 1
              set n n + i
            return n
            """, "6:TTT", """
            public static string Trace = "";
            private static void Tick() { Trace += "T"; }
            """);

    [Theory]
    [InlineData("checked", "throws:OverflowException")]
    [InlineData("unchecked", "1")]
    public void ReEvaluatedFor_PreservesOverflowPolicy(string overflow, string expected)
        => AssertObservation("""
            var int:n = 0
            for i = 2147483647; n < 2; i = i + 1
              if i < 0
                return 1
              set n n + 1
            return 0
            """, expected, overflow: overflow);

    [Fact]
    public void ReEvaluatedFor_UpdateComputedStoreKeepsOperandOrder()
        => AssertObservation("""
            var int:n = 0
            for i = 0; i < 2; Store()[Key()] = Value()
              set i i + 1
              set n n + 1
            return n
            """, "2:AKVAKV", """
            public static string Trace = "";
            public static int[] Values = new int[1];
            private static int[] Store() { Trace += "A"; return Values; }
            private static int Key() { Trace += "K"; return 0; }
            private static int Value() { Trace += "V"; return 1; }
            """, effectCodes: "mut,alloc");

    [Fact]
    public void NativeSet_ComputedStoreEvaluatesReceiverIndexAndValueOnce()
        => AssertObservation("""
            set Store()[Key()] Value()
            return 1
            """, "1:AKV", """
            public static string Trace = "";
            public static int[] Values = new int[1];
            private static int[] Store() { Trace += "A"; return Values; }
            private static int Key() { Trace += "K"; return 0; }
            private static int Value() { Trace += "V"; return 1; }
            """, effectCodes: "mut,alloc");

    [Fact]
    public void NativeDo_PreservesUnassignedLocalAndFirstIteration()
        => AssertObservation("""
            var int:result
            var int:i = 0
            do
              set result i
              set i i + 1
            while i < 2
            return result
            """, "1");

    [Fact]
    public void ReEvaluatedFor_ContinueAndBreakRunFinallyBeforeTheNextLoopAction()
        => AssertObservation("""
            var int:n = 0
            for i = 0; i < 3; i = i + 1
              try
                if i == 1
                  continue
                if i == 2
                  break
                set n n + 1
              finally
                set n n + 10
            return n
            """, "31");

    [Fact]
    public void NativeDo_ContinueReachesTrailingTestAndDoesNotSkipFirstIteration()
        => AssertObservation("""
            var int:n = 0
            do
              set n n + 1
              continue
            while n < 3
            return n
            """, "3");

    [Fact]
    public void NativeWhile_AndIfElseRetainBodyOrder()
        => AssertObservation("""
            var int:n = 0
            var int:sum = 0
            while n < 4
              set n n + 1
              if n % 2 == 0
                set sum sum + n
              else
                set sum sum - n
            return sum
            """, "2");

    [Fact]
    public void TryCatchFilterFinally_PreservesFilterOrderAndExceptionIdentity()
        => AssertObservation("""
            var int:n = 0
            try
              Fail()
            catch System.InvalidOperationException:first when Filter(1)
              set n 10
            catch System.InvalidOperationException:second when Filter(2)
              set n 20
            finally
              Release()
            return n
            """, "20:X12Z", """
            public static string Trace = "";
            private static void Fail() { Trace += "X"; throw new System.InvalidOperationException(); }
            private static bool Filter(int n) { Trace += n.ToString(); return n == 2; }
            private static void Release() { Trace += "Z"; }
            """, effectCodes: "mut,throw,alloc");

    [Fact]
    public void Using_ResourceExpressionRunsOnceAndDisposesOnReturn()
        => AssertObservation("""
            using Acquire()
              return 1
            """, "1:AD", """
            public static string Trace = "";
            private static Resource Acquire()
            {
                Trace += "A";
                return new Resource();
            }
            """, declarations: NativeDisposable(), effectCodes: "mut,alloc", nativeMethods: """
              func Acquire private () → Resource
                set Instrumentation.Trace Instrumentation.Trace + "A"
                return new Resource()

            """);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndexedStoreVisitors_EmitNativeSetAndEvaluateOperandsOnce(bool dictionaryPut)
    {
        var span = new TextSpan(0, 0, 1, 1);
        var index = new CallExpressionNode(span, "Index", []);
        var value = new CallExpressionNode(span, "Value", []);
        StatementNode store = dictionaryPut
            ? new DictionaryPutNode(span, "items", index, value)
            : new CollectionSetIndexNode(span, "items", index, value);
        var function = new FunctionNode(span, "f001", "Store", Visibility.Public, [],
            null, null, [store], new AttributeCollection());
        var module = new ModuleNode(span, "m001", "Stores", [], [function], new AttributeCollection());
        var emitted = new CalorEmitter().Emit(module).Split('\n')
            .Single(line => line.TrimStart().StartsWith("set ", StringComparison.Ordinal)).Trim();
        Assert.Equal("set items[Index()] Value()", emitted);
        AssertObservation("var int[]:items = new int[] { 0 }\n" + emitted + "\nreturn items[0]",
            "7:IV", """
            public static string Trace = "";
            private static int Index() { Trace += "I"; return 0; }
            private static int Value() { Trace += "V"; return 7; }
            """, effectCodes: "mut,alloc");
    }

    private static string NativeDisposable()
        => """
              class Resource
                implements System.IDisposable
                func Dispose () → void
                  ! mut
                  set Instrumentation.Trace Instrumentation.Trace + "D"

            """;

    [Fact]
    public void Using_ReturnedNativeResourceStillChargesDisposeEffects()
    {
        const string source = """
            module DisposalEffects
              class Resource
                implements System.IDisposable
                field int:Calls static
                func Dispose public ()
                  ! mut
                  set Calls Calls + 1
              func Acquire () → Resource
                ! alloc
                return new Resource()
              func Probe () → int
                ! alloc
                using Acquire()
                  return 1
            """;
        var result = Program.Compile(source, "using-effects.calr");
        Assert.Contains(result.Diagnostics.Errors, diagnostic =>
            diagnostic.Message.Contains("'Probe'", StringComparison.Ordinal)
            && diagnostic.Message.Contains("'mut'", StringComparison.Ordinal));
    }

    [Fact]
    public void PrimitiveThisFieldCompound_ReadsBeforeTheMutatingRightOperand()
    {
        const string csharp = """
            public class Counters
            {
                private int count;
                private int Next() { count = 10; return 1; }
                private void Add() { count += Next(); }
                public static int Probe()
                {
                    var counter = new Counters();
                    counter.Add();
                    return counter.count;
                }
            }
            """;
        var conversion = new CSharpToCalorConverter().Convert(csharp);
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        Assert.Empty(conversion.Losses);
        Assert.DoesNotContain("raw ", conversion.CalorSource);
        Assert.DoesNotContain('§', conversion.CalorSource!);
        var type = Load(Compile(conversion.CalorSource!).GeneratedCode);
        Assert.Equal(1, type.GetMethod("Probe")!.Invoke(null, null));
    }

    [Fact]
    public void Lock_ResourceExpressionRunsOnce()
        => AssertObservation("""
            var int:n = 0
            lock Gate()
              set n 1
            return n
            """, "1:G", """
            public static string Trace = "";
            public static object GateValue = new object();
            private static object Gate() { Trace += "G"; return GateValue; }
            """, effectCodes: "mut,alloc");

    [Theory]
    [InlineData("object")]
    [InlineData("System.Object")]
    [InlineData("Root")]
    public void StaticObjectInitializer_UsesTheSelectedClrConstructorContract(string spelling)
    {
        var source = $$"""
            module Initializers
              using Root = System.Object
              class Holder
                field int:Value public static = 9
                field {{spelling}}:Gate public static = new {{spelling}}()
              func Probe () → int
                ! alloc
                return Holder.Value
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var parsed = Parse(candidate);
            var creation = Assert.IsType<NewExpressionNode>(parsed.Classes.Single().Fields[1].DefaultValue);
            var bindings = CallGraphAnalysis.ResolveOperatorCalls(parsed);
            var key = Assert.Single(bindings.StaticInitializerConstructors);
            Assert.Same(creation, key.Key);
            Assert.False(key.Value.FromStringFallback);
            Assert.Equal(EffectMemberKind.Constructor, key.Value.Kind);
            Assert.Equal("System.Object", key.Value.DeclaringType);
            Assert.Empty(key.Value.ParameterTypes!);
            var resolution = new EffectResolver(new ManifestLoader(loadUserLevelManifests: false))
                .Resolve(key.Value);
            Assert.Equal(EffectResolutionStatus.PureExplicit, resolution.Status);
            Assert.True(resolution.Effects.IsEmpty);

            var tree = CSharpSyntaxTree.ParseText(new CSharpEmitter().Emit(parsed));
            var projection = CSharpCompilation.Create("InitializerAuthority", [tree],
                GeneratedCSharpCompiler.References,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Assert.DoesNotContain(projection.GetDiagnostics(),
                diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            var selected = Assert.IsAssignableFrom<IMethodSymbol>(projection.GetSemanticModel(tree).GetSymbolInfo(
                tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Single()).Symbol);
            var clrConstructor = Assert.Single(projection.GetSpecialType(SpecialType.System_Object).InstanceConstructors,
                constructor => constructor.Parameters.Length == 0);
            Assert.True(SymbolEqualityComparer.Default.Equals(selected, clrConstructor));

            Assert.Equal(9, Load(Compile(candidate).GeneratedCode).GetMethod("Probe")!.Invoke(null, null));
            AssertMissingEffect(candidate.Replace("! alloc", "!", StringComparison.Ordinal), "Probe", "alloc");
        }
    }

    [Fact]
    public void StaticObjectInitializer_ChargesSiblingAutoPropertyAllocation()
    {
        const string source = """
            module Initializers
              class Holder
                field int:Value public static = 9
                property object:Gate static = new object()
                  get public
              func Probe () → int
                ! alloc
                return Holder.Value
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var parsed = Parse(candidate);
            Assert.Same(parsed.Classes.Single().Properties.Single().DefaultValue,
                Assert.Single(CallGraphAnalysis.ResolveOperatorCalls(parsed).StaticInitializerConstructors).Key);
            Assert.Equal(9, Load(Compile(candidate).GeneratedCode).GetMethod("Probe")!.Invoke(null, null));
            AssertMissingEffect(candidate.Replace("! alloc", "!", StringComparison.Ordinal), "Probe", "alloc");
        }
    }

    [Theory]
    [InlineData("field string:Other public static = System.Environment.CurrentDirectory")]
    [InlineData("property string:Other static = System.Environment.CurrentDirectory\n      get public")]
    [InlineData("field object:Other public static = Make()")]
    // System.Random's constructor has a manifest contract ('rand') since the 0.29
    // manifest was restored; ArrayList's has none.
    [InlineData("field System.Collections.ArrayList:Other public static = new System.Collections.ArrayList()")]
    public void StaticObjectInitializer_DoesNotHideUnprovedSiblingOperations(string other)
    {
        var source = $$"""
            module Initializers
              class Holder
                field int:Value public static = 9
                field object:Gate public static = new object()
                {{other}}
                func Make public static () → object
                  ! alloc
                  return new System.Version()
              func Probe () → int
                ! alloc
                return Holder.Value
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
            AssertInitializationUnknown(candidate);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("conditional")]
    [InlineData("opaque")]
    public void StaticObjectInitializer_UnprovedOwnersRemainInitializationBoundaries(string boundary)
    {
        const string payload = "public static object Extra = new object();";
        var member = boundary switch
        {
            "conditional" => "    pp HIDDEN\n      field int:Extra public static = 1\n",
            "opaque" => $"    raw member {Encoding.UTF8.GetByteCount(payload)}\n{payload}\n",
            _ => ""
        };
        var source = $"module Initializers\n  class Holder{(boundary == "partial" ? " partial" : "")}\n" +
            "    field int:Value public static = 9\n    field object:Gate public static = new object()\n" +
            member + "  func Probe () → int\n    ! alloc\n    return Holder.Value\n";
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var parsed = Parse(candidate);
            var diagnostics = new DiagnosticBag();
            new EffectEnforcementPass(diagnostics).Enforce(parsed);
            AssertUnknownInitialization(diagnostics);
            Assert.True(Program.Compile(candidate).HasErrors);
        }
    }

    [Theory]
    [InlineData("Foreign.Object")]
    [InlineData("Local")]
    public void StaticObjectInitializer_LookalikeAndAliasedSourceConstructorsAreNotClrAuthority(string spelling)
    {
        var source = $$"""
            module Initializers Foreign
              using Local = Foreign.Object
              class Object
                field int:Calls public static = 0
                ctor ()
                  set Calls Calls + 1
              class Holder
                field int:Value public static = 9
                field {{spelling}}:Gate public static = new {{spelling}}()
              func Probe () → int
                ! alloc,mut
                return Holder.Value
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var parsed = Parse(candidate);
            Assert.Empty(CallGraphAnalysis.ResolveOperatorCalls(parsed).StaticInitializerConstructors);
            // The selected source constructor is the authority: its mutation is
            // charged, which the CLR System.Object() contract (alloc only) would not.
            _ = Compile(candidate);
            var allocOnly = candidate.Replace("! alloc, mut", "! alloc", StringComparison.Ordinal)
                .Replace("! alloc,mut", "! alloc", StringComparison.Ordinal);
            Assert.NotEqual(candidate, allocOnly);
            AssertMissingEffect(allocOnly, "Probe", "mut");
            var type = Load(new CSharpEmitter().Emit(parsed));
            Assert.Equal(9, type.GetMethod("Probe")!.Invoke(null, null));
            Assert.Equal(1, type.Assembly.GetType("Foreign.Object")!.GetField("Calls")!.GetValue(null));
        }
    }

    [Theory]
    [InlineData("field string:Broken public static = new object()")]
    [InlineData("field object:Broken public static = new object(1)")]
    public void StaticObjectInitializer_FailedProjectionProvidesNoConstructorAuthority(string broken)
    {
        var source = $$"""
            module Initializers
              class Holder
                field int:Value public static = 9
                field object:Gate public static = new object()
                {{broken}}
              func Probe () → int
                ! alloc
                return Holder.Value
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var parsed = Parse(candidate);
            Assert.Empty(CallGraphAnalysis.ResolveOperatorCalls(parsed).StaticInitializerConstructors);
            var diagnostics = new DiagnosticBag();
            new EffectEnforcementPass(diagnostics).Enforce(parsed);
            AssertUnknownInitialization(diagnostics);
            Assert.True(Program.Compile(candidate).HasErrors);
        }
    }

    [Fact]
    public void StaticObjectInitializer_ChargesStaticConstructorAndInitializesOnce()
    {
        const string source = """
            module Initializers
              class Holder
                field int:Calls public static = 0
                field object:Gate public static = new object()
                ctor static ()
                  set Calls Calls + 1
              func Probe () → int
                ! alloc,mut
                var int:n = 0
                lock Holder.Gate
                  set n n + 1
                lock Holder.Gate
                  set n n + 1
                return n + Holder.Calls
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
            Assert.Equal(3, Load(Compile(candidate).GeneratedCode).GetMethod("Probe")!.Invoke(null, null));
        foreach (var (row, effect) in new[] { ("! alloc", "mut"), ("! mut", "alloc") })
        {
            var missing = source.Replace("! alloc,mut", row, StringComparison.Ordinal);
            foreach (var candidate in new[] { missing, new CalorEmitter().Emit(Parse(missing)) })
                AssertMissingEffect(candidate, "Probe", effect);
        }
    }

    [Fact]
    public void UnsafeFixed_RetainsTheNativeFixedBlock()
        => AssertObservation("""
            var int:n = 0
            unsafe
              fixed byte*:p = new byte[] {1}
                set n 1
            return n
            """, "1", effectCodes: "alloc,unsafe");

    [Fact]
    public void BlockMatch_ExecutesOnlyTheSelectedArm()
        => AssertObservation("""
            var int:n = 2
            var int:result = 0
            match n
              case 0
                set result 10
              case 2
                set result 20
              case _
                set result 30
            return result
            """, "20");

    [Theory]
    [InlineData(false, "GHAGHR")]
    [InlineData(true, "GHNGHN")]
    public void EventNodes_EvaluateReceiverThenHandlerOnceWithoutReadingTheEvent(
        bool nullReceiver, string expected)
    {
        var target = new FieldAccessNode(default, new CallExpressionNode(default, "Source", []), "Changed");
        var handler = new CallExpressionNode(default, "MakeHandler", []);
        var subscribe = new EventSubscribeNode(default, target, handler).Accept(new CSharpEmitter());
        var unsubscribe = new EventUnsubscribeNode(default, target, handler).Accept(new CSharpEmitter());
        var source = $$"""
            public class EventProbe
            {
                private static string Trace = "";
                public event System.Action Changed
                {
                    add { Trace += "A"; }
                    remove { Trace += "R"; }
                }
                private static EventProbe Source()
                {
                    Trace += "G";
                    return {{(nullReceiver ? "null" : "new EventProbe()")}};
                }
                private static System.Action MakeHandler() { Trace += "H"; return Handle; }
                private static void Handle() { }
                public static string Probe()
                {
                    try { {{subscribe}} } catch (System.NullReferenceException) { Trace += "N"; }
                    try { {{unsubscribe}} } catch (System.NullReferenceException) { Trace += "N"; }
                    return Trace;
                }
            }
            """;
        var type = Load(source);
        Assert.Equal(expected, type.GetMethod("Probe")!.Invoke(null, null));
        var conversion = new CSharpToCalorConverter().Convert(source);
        Assert.Empty(conversion.Losses);
        var converted = Load(Compile(conversion.CalorSource!).GeneratedCode);
        Assert.Equal(expected, converted.GetMethod("Probe")!.Invoke(null, null));
    }

    [Fact]
    public void EventStatements_ChargeOnlyTheSelectedAccessor()
    {
        const string source = """
            module Events
              class Hub
                event System.Action:Changed
                  add
                    System.Console.WriteLine("added")
                  remove
                    return
                func Attach (System.Action:handler ! unknown)
                  ! mut
                  add Changed handler
                func Detach (System.Action:handler ! unknown)
                  ! mut
                  remove Changed handler
            """;
        var diagnostics = new DiagnosticBag();
        new EffectEnforcementPass(diagnostics).Enforce(Parse(source));
        Assert.Contains(diagnostics.Errors, error => error.Code == DiagnosticCode.ForbiddenEffect
            && error.Message.Contains("'Attach'", StringComparison.Ordinal)
            && error.Message.Contains("'cw'", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics.Errors, error => error.Message.Contains("'Detach'", StringComparison.Ordinal));
    }

    [Fact]
    public void EventLikeNames_DoNotTurnOrdinaryCompoundStoresOrCallsIntoSubscriptions()
    {
        const string source = """
            public class Hub
            {
                public System.Action? Changed;
                public int Click;
                private void add() { }
                private void remove() { }
                public void Wire(Hub other, System.Action handler, int delta)
                {
                    other.Changed += handler;
                    other.Changed -= handler;
                    other.Click += delta;
                    add();
                    remove();
                }
            }
            """;
        var conversion = new CSharpToCalorConverter().Convert(source);
        Assert.Equal(2, conversion.Losses.Count);
        Assert.All(conversion.Losses, loss => Assert.Equal("compound-assignment-order", loss.Feature));
        var body = Parse(conversion.CalorSource!).Classes.Single().Methods.Single(m => m.Name == "Wire").Body;
        Assert.DoesNotContain(body, statement => statement is EventSubscribeNode or EventUnsubscribeNode);
        Assert.Equal(new[] { "other.Changed += handler;", "other.Changed -= handler;" },
            body.OfType<RawCSharpNode>().Select(raw => raw.CSharpCode.Trim()));
        Assert.Single(body.OfType<AssignmentStatementNode>());
        Assert.Contains("add()", conversion.CalorSource);
        Assert.Contains("remove()", conversion.CalorSource);
    }

    [Fact]
    public void EventProbeEnvelope_RejectsUnmarkedInteropAndConvertsNativeAccessors()
    {
        const string source = """
            module EventProbe
              class Hub
                field int:Calls public = 0
                event System.Action:Changed
                  add
                    set Calls Calls + 1
                  remove
                    set Calls Calls + 10
                func Handle private () → void
                  return
                func Source private () → Hub
                  return this
                func MakeHandler private () → System.Action ! unknown
                  return Handle
                func Probe () → int
                  ! mut
                  let System.Action:handler = Handle
                  raw statement 19
            Changed += handler;
                  raw statement 19
            Changed -= handler;
                  raw statement 34
            Source().Changed += MakeHandler();
                  raw statement 34
            Source().Changed -= MakeHandler();
                  return Calls
            """;
        foreach (var program in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            Assert.Equal(new[]
            {
                "Changed += handler;", "Changed -= handler;",
                "Source().Changed += MakeHandler();", "Source().Changed -= MakeHandler();"
            }, new Lexer(program, new DiagnosticBag()).TokenizeAll()
                .Where(token => token.Value is RawCSharpFrame)
                .Select(token => ((RawCSharpFrame)token.Value!).Code));
            AssertUnmarkedInteropRejected(program, 4);
        }

        const string original = """
            public class Hub
            {
                public int Calls = 0;
                public event System.Action Changed
                {
                    add { Calls = Calls + 1; }
                    remove { Calls = Calls + 10; }
                }
                private void Handle() { return; }
                private Hub Source() { return this; }
                private System.Action MakeHandler() { return Handle; }
                public int Probe()
                {
                    System.Action handler = Handle;
                    Changed += handler;
                    Changed -= handler;
                    Source().Changed += MakeHandler();
                    Source().Changed -= MakeHandler();
                    return Calls;
                }
            }
            """;
        var originalType = Load(original);
        Assert.Equal(22, originalType.GetMethod("Probe")!.Invoke(Activator.CreateInstance(originalType), null));
        var conversion = new CSharpToCalorConverter().Convert(original);
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        Assert.Empty(conversion.Losses);
        foreach (var program in new[] { conversion.CalorSource,
            new CalorEmitter().Emit(Parse(conversion.CalorSource!)) })
        {
            var type = Load(Compile(program!).GeneratedCode);
            Assert.Equal(22, type.GetMethod("Probe")!.Invoke(Activator.CreateInstance(type), null));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PrintVisitor_EmitsNativeConsoleCallAndEvaluatesItsOperandOnce(bool writeLine)
    {
        var span = new TextSpan(0, 0, 1, 1);
        var statement = new PrintStatementNode(span, new CallExpressionNode(span, "Next", []), writeLine);
        var function = new FunctionNode(span, "f001", "Store", Visibility.Public, [],
            null, null, [statement], new AttributeCollection());
        var module = new ModuleNode(span, "m001", "Printing", [], [function], new AttributeCollection());
        var emitted = new CalorEmitter().Emit(module).Split('\n')
            .Single(line => line.TrimStart().StartsWith("System.Console.", StringComparison.Ordinal)).Trim();
        Assert.Equal($"System.Console.{(writeLine ? "WriteLine" : "Write")}(Next())", emitted);
        AssertObservation(emitted + "\nreturn Count()", "1", """
            public static int Calls;
            private static int Next() { Calls++; return 42; }
            private static int Count() { return Calls; }
            """, effectCodes: "mut,cw");
    }

    [Theory]
    [InlineData("", 13)]
    [InlineData("FIRST", 11)]
    [InlineData("SECOND", 12)]
    [InlineData("FIRST,SECOND", 11)]
    public void StatementPreprocessor_PreservesEveryBranchAndFollowingSibling(string symbols, int expected)
    {
        const string source = """
            module Conditions
              func Probe () → int
                !
                var int:n = 0
                pp FIRST
                  set n 1
                pp elif SECOND
                  set n 2
                pp else
                  set n 3
                set n n + 10
                return n
            """;
        foreach (var program in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var type = Load(Compile(program).GeneratedCode,
                symbols.Split(',', StringSplitOptions.RemoveEmptyEntries));
            Assert.Equal(expected, type.GetMethod("Probe")!.Invoke(null, null));
        }
    }

    [Theory]
    [InlineData("", 3)]
    [InlineData("OUTER", 2)]
    [InlineData("OUTER,INNER", 1)]
    [InlineData("INNER", 3)]
    public void StatementPreprocessor_NestedElseStaysWithItsOwner(string symbols, int expected)
    {
        const string source = """
            module Conditions
              func Probe () → int
                !
                var int:n = 0
                pp OUTER
                  pp INNER
                    set n 1
                  pp else
                    set n 2
                pp else
                  set n 3
                return n
            """;
        foreach (var program in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var type = Load(Compile(program).GeneratedCode,
                symbols.Split(',', StringSplitOptions.RemoveEmptyEntries));
            Assert.Equal(expected, type.GetMethod("Probe")!.Invoke(null, null));
        }
    }

    [Theory]
    [InlineData("", 13)]
    [InlineData("FIRST", 11)]
    [InlineData("SECOND", 12)]
    [InlineData("FIRST,SECOND", 11)]
    public void StatementPreprocessor_AlternateDeclarationsRemainVisibleToTheirFollowingSibling(
        string symbols, int expected)
    {
        const string source = """
            module Conditions
              func Probe () → int
                !
                pp FIRST
                  let int:value = 1
                pp elif SECOND
                  let int:value = 2
                pp else
                  let int:value = 3
                return value + 10
            """;
        foreach (var program in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var type = Load(Compile(program).GeneratedCode,
                symbols.Split(',', StringSplitOptions.RemoveEmptyEntries));
            Assert.Equal(expected, type.GetMethod("Probe")!.Invoke(null, null));
        }
    }

    [Theory]
    [InlineData("pp", "valid same-line")]
    [InlineData("pp FLAG &&", "valid same-line")]
    [InlineData("pp elif FLAG", "preceding branch")]
    [InlineData("pp else", "preceding branch")]
    [InlineData("pp FLAG\n  return 1\npp else FLAG", "cannot carry a condition")]
    [InlineData("pp FLAG\n  return 1\npp else\n  return 2\npp else", "preceding branch")]
    [InlineData("pp FLAG\n  return 1\npp else\n  return 2\npp elif OTHER", "preceding branch")]
    public void StatementPreprocessor_RejectsMalformedAndOrphanContinuations(string body, string message)
    {
        var source = "module Conditions\n  func Probe () → int\n    !\n" +
            string.Join("\n", body.Split('\n').Select(line => "    " + line)) + "\n      return 3";
        var diagnostics = new DiagnosticBag();
        _ = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.Contains(diagnostics.Errors, diagnostic => diagnostic.Message.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public void StatementPreprocessor_ConverterRetainsExactInactiveStatementsInEveryBranch()
    {
        const string csharp = """
            public static class Conditions
            {
                public static int Probe()
                {
                    int n = 0;
            #if FIRST
                    n = 1;
            #elif SECOND
                    n = 2;
            #else
                    n = 3;
            #endif
                    return n;
                }
            }
            """;
        var conversion = new CSharpToCalorConverter().Convert(csharp);
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        Assert.Equal(2, conversion.Losses.Count);
        Assert.All(conversion.Losses, loss =>
        {
            Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
            Assert.Equal("preprocessor-disabled", loss.Feature);
        });
        Assert.Contains("pp FIRST", conversion.CalorSource);
        Assert.Contains("pp elif SECOND", conversion.CalorSource);
        foreach (var (symbols, expected) in new[] { ("", 3), ("FIRST", 1), ("SECOND", 2), ("FIRST,SECOND", 1) })
        {
            var type = Load(Compile(conversion.CalorSource!).GeneratedCode,
                symbols.Split(',', StringSplitOptions.RemoveEmptyEntries));
            Assert.Equal(expected, type.GetMethod("Probe")!.Invoke(null, null));
        }
    }

    [Fact]
    public void GotoLabel_PreservesAnEscapedNameAndJumpsOverTheBody()
        => AssertObservation("""
            var int:n = 0
            goto @return
            set n 100
            @return:
            set n n + 1
            return n
            """, "1");

    [Theory]
    [InlineData(">= 90", 95, "1")]
    [InlineData("> 90", 90, "0")]
    [InlineData("<= 90", 90, "1")]
    [InlineData("< 90", 95, "0")]
    public void RelationalMatchPattern_PreservesItsOperator(string pattern, int value, string expected)
        => AssertObservation($"return match {value}\n  case {pattern} → 1\n  case _ → 0", expected);

    [Theory]
    [InlineData("(and > 0 < 10)", 0, "0")]
    [InlineData("(and > 0 < 10)", 1, "1")]
    [InlineData("(and > 0 < 10)", 9, "1")]
    [InlineData("(and > 0 < 10)", 10, "0")]
    [InlineData("(and >= 10 < 100)", 9, "0")]
    [InlineData("(and >= 10 < 100)", 10, "1")]
    [InlineData("(and >= 10 < 100)", 99, "1")]
    [InlineData("(and >= 10 < 100)", 100, "0")]
    [InlineData("(or < -10 >= 10)", -11, "1")]
    [InlineData("(or < -10 >= 10)", -10, "0")]
    [InlineData("(or < -10 >= 10)", 9, "0")]
    [InlineData("(or < -10 >= 10)", 10, "1")]
    [InlineData("(and > (1 + 1) <= (3 * 3))", 2, "0")]
    [InlineData("(and > (1 + 1) <= (3 * 3))", 3, "1")]
    [InlineData("(and > (1 + 1) <= (3 * 3))", 9, "1")]
    [InlineData("(and > (1 + 1) <= (3 * 3))", 10, "0")]
    [InlineData("(and (or < -10 > 10) < 100)", -11, "1")]
    [InlineData("(and (or < -10 > 10) < 100)", 0, "0")]
    [InlineData("(and (or < -10 > 10) < 100)", 11, "1")]
    [InlineData("(and (or < -10 > 10) < 100)", 100, "0")]
    public void RelationalPatternCombinators_PreserveOperandBoundaries(
        string pattern, int value, string expected)
        => AssertObservation($"return match {value}\n  case {pattern} → 1\n  case _ → 0", expected);

    [Fact]
    public void Original094Patterns_ConvertAndReemitNativelyWithIndependentClrOracles()
    {
        var path = Path.Combine(CliTestHarness.FindRepoRoot(),
            "tests/TestData/CSharpImport/Level5_Advanced/094_PatternMatching.cs");
        var bytes = File.ReadAllBytes(path);
        var source = File.ReadAllText(path);
        var conversion = new CSharpToCalorConverter().Convert(source);
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        Assert.Empty(conversion.Losses);
        Assert.Equal(0, conversion.InteropPreservationCount);
        Assert.Equal(0, conversion.LossySubstitutionCount);
        Assert.Equal(0, conversion.DropCount);
        Assert.DoesNotContain("raw ", conversion.CalorSource!);
        Assert.DoesNotContain('§', conversion.CalorSource!);

        var native = Parse(conversion.CalorSource!);
        var methods = Assert.Single(native.Classes).Methods;
        Assert.Equal(new[] { "DescribeObject", "DescribeNumber", "GetLength" },
            methods.Select(method => method.Name));
        var numberMatch = Assert.IsType<MatchExpressionNode>(
            Assert.IsType<ReturnStatementNode>(methods[1].Body.Single()).Expression);
        Assert.Equal(5, numberMatch.Cases.Count);
        static (string Operator, long Value) Relational(PatternNode pattern)
        {
            var relation = Assert.IsType<RelationalPatternNode>(pattern);
            return (relation.Operator, Assert.IsType<IntLiteralNode>(relation.Value).Value);
        }
        Assert.Equal(("<", 0L), Relational(numberMatch.Cases[0].Pattern));
        Assert.Equal(0L, Assert.IsType<IntLiteralNode>(
            Assert.IsType<LiteralPatternNode>(numberMatch.Cases[1].Pattern).Literal).Value);
        var small = Assert.IsType<AndPatternNode>(numberMatch.Cases[2].Pattern);
        var medium = Assert.IsType<AndPatternNode>(numberMatch.Cases[3].Pattern);
        Assert.Equal((">", 0L), Relational(small.Left));
        Assert.Equal(("<", 10L), Relational(small.Right));
        Assert.Equal((">=", 10L), Relational(medium.Left));
        Assert.Equal(("<", 100L), Relational(medium.Right));
        Assert.IsType<WildcardPatternNode>(numberMatch.Cases[4].Pattern);

        var reemitted = new CalorEmitter().Emit(native);
        Assert.DoesNotContain("raw ", reemitted);
        Assert.DoesNotContain('§', reemitted);
        foreach (var code in new[] { source, Compile(conversion.CalorSource!).GeneratedCode,
            Compile(reemitted).GeneratedCode })
        {
            var owner = LoadAssembly(code).GetType("PatternMatching.Patterns")!;
            Assert.True(owner.IsAbstract && owner.IsSealed);
            var describeNumber = owner.GetMethod("DescribeNumber")!;
            Assert.Equal(typeof(string), describeNumber.ReturnType);
            Assert.Equal(typeof(int), Assert.Single(describeNumber.GetParameters()).ParameterType);
            foreach (var n in Enumerable.Range(-105, 215).Append(int.MinValue).Append(int.MaxValue))
            {
                var expected = n < 0 ? "negative" : n == 0 ? "zero" : n < 10 ? "small positive"
                    : n < 100 ? "medium positive" : "large positive";
                Assert.Equal(expected, describeNumber.Invoke(null, [n]));
            }
            var describeObject = owner.GetMethod("DescribeObject")!;
            Assert.Equal(typeof(string), describeObject.ReturnType);
            Assert.Equal(typeof(object), Assert.Single(describeObject.GetParameters()).ParameterType);
            foreach (var (input, expected) in new (object?, string)[]
            {
                (int.MinValue, "Integer: -2147483648"), (0, "Integer: 0"),
                (int.MaxValue, "Integer: 2147483647"), ("", "String: "), ("text", "String: text"),
                (false, "Boolean: False"), (true, "Boolean: True"), (null, "Unknown"),
                (7L, "Unknown"), (new object(), "Unknown")
            })
                Assert.Equal(expected, describeObject.Invoke(null, [input]));
            var getLength = owner.GetMethod("GetLength")!;
            Assert.Equal(typeof(int), getLength.ReturnType);
            Assert.Equal(typeof(object), Assert.Single(getLength.GetParameters()).ParameterType);
            foreach (var (input, expected) in new (object?, int)[]
            {
                ("", 0), ("text", 4), (Array.Empty<int>(), 0), (new[] { -1, 0, 7 }, 3),
                (null, 0), (7, -1), (false, -1), (new byte[2], -1), (new object(), -1)
            })
                Assert.Equal(expected, getLength.Invoke(null, [input]));
        }
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(110, "110")]
    [InlineData(50, "0")]
    public void GuardedVarPattern_PreservesEscapedBindingAndGuard(int value, string expected)
        => AssertObservation($"return match {value}\n  case var @return when @return > 100 → @return\n  case _ → 0",
            expected);

    [Theory]
    [InlineData("Calculator.Box<int> v when v.Active", "v")]
    [InlineData("Calculator.Box<int> { Active: true } v", "v")]
    [InlineData("Calculator.Box<int> { Active: true, } v", "v")]
    public void NativeCarrierPatterns_PreserveTypePropertyBindingAndRuntimeCases(string pattern, string binding)
    {
        var source = $$"""
            module PatternTests Calculator
              class Box<T>
                field bool:Active
                field T?:Value
              func Probe (object:value) → int
                !
                return match value
                  case {{pattern}} → {{binding}}.Value
                  case _ → -1
            """;
        var parsed = Parse(source);
        var match = Assert.IsType<MatchExpressionNode>(
            Assert.IsType<ReturnStatementNode>(parsed.Functions.Single().Body.Single()).Expression);
        var typed = match.Cases[0].Pattern is AndPatternNode combined
            ? Assert.IsType<TypePatternNode>(combined.Left)
            : Assert.IsType<TypePatternNode>(match.Cases[0].Pattern);
        Assert.Equal("Calculator.Box<int>", typed.TypeName);
        Assert.Equal(binding.TrimStart('@'), typed.BindingName);
        Assert.Equal(typed.TypeName, source.Substring(typed.TypeNameSpan.Start, typed.TypeNameSpan.Length));
        Assert.Equal(binding, source.Substring(typed.BindingSpan!.Value.Start, typed.BindingSpan.Value.Length));
        var emitted = new CalorEmitter().Emit(parsed);
        Assert.DoesNotContain('§', emitted);
        foreach (var program in new[] { source, emitted })
        {
            var owner = Load(Compile(program).GeneratedCode);
            var probe = owner.GetMethod("Probe")!;
            var definition = owner.Assembly.GetType("Calculator.Box`1")!;
            var integers = definition.MakeGenericType(typeof(int));
            foreach (var active in new[] { true, false })
                foreach (var value in new[] { int.MinValue, -1, 0, 7, int.MaxValue })
                {
                    var input = Activator.CreateInstance(integers)!;
                    integers.GetField("Active")!.SetValue(input, active);
                    integers.GetField("Value")!.SetValue(input, value);
                    Assert.Equal(active ? value : -1, probe.Invoke(null, [input]));
                }
            var strings = definition.MakeGenericType(typeof(string));
            var wrongType = Activator.CreateInstance(strings)!;
            strings.GetField("Active")!.SetValue(wrongType, true);
            strings.GetField("Value")!.SetValue(wrongType, "not an integer");
            foreach (var input in new[] { wrongType, new object(), null })
                Assert.Equal(-1, probe.Invoke(null, [input]));
        }
    }

    [Fact]
    public void NativePropertyPatterns_RetainEveryMemberPredicate()
    {
        const string source = """
            module PropertyTests Calculator
              class Box<T>
                field bool:Active
                field T?:Value
              func Probe (Calculator.Box<int>:value) → int
                !
                return match value
                  case { Active: true, Value: 7 } → 1
                  case _ → 0
            """;
        var parsed = Parse(source);
        var match = Assert.IsType<MatchExpressionNode>(
            Assert.IsType<ReturnStatementNode>(parsed.Functions.Single().Body.Single()).Expression);
        var property = Assert.IsType<PropertyPatternNode>(match.Cases[0].Pattern);
        Assert.Equal(new[] { "Active", "Value" }, property.Matches.Select(member => member.PropertyName));
        foreach (var program in new[] { source, new CalorEmitter().Emit(parsed) })
        {
            var owner = Load(Compile(program).GeneratedCode);
            var carrier = owner.Assembly.GetType("Calculator.Box`1")!.MakeGenericType(typeof(int));
            foreach (var active in new[] { true, false })
                foreach (var value in new[] { 0, 7, 8 })
                {
                    var input = Activator.CreateInstance(carrier)!;
                    carrier.GetField("Active")!.SetValue(input, active);
                    carrier.GetField("Value")!.SetValue(input, value);
                    Assert.Equal(active && value == 7 ? 1 : 0, owner.GetMethod("Probe")!.Invoke(null, [input]));
                }
        }
    }

    [Theory]
    [InlineData("Calculator.Option<int>", "{ IsSome: true, Value: var v }", false)]
    [InlineData("object", "Calculator.Option<int> { IsSome: true, Value: var v }", false)]
    [InlineData("object", "Calculator.Option<int> { IsSome: true, Value: var v } carrier", false)]
    [InlineData("Calculator.Option<int>", "{ IsSome: true, Value: var v }", true)]
    public void NativePropertyPayloadCapture_UsesDeclaredGenericMemberType(
        string inputType, string pattern, bool properties)
    {
        var source = $$"""
            module Captures Calculator
              class Option<T>
                field bool:IsSome public
                field T?:Value public
              func Probe ({{inputType}}:value) → int
                !
                return match value
                  case {{pattern}} → v
                  case _ → -1
            """;
        if (properties)
            source = source.Replace("field bool:IsSome public", "property bool:IsSome public\n      get\n      set")
                .Replace("field T?:Value public", "property T?:Value public\n      get\n      set");
        void Set(Type type, object instance, string name, object value)
        {
            if (properties)
                type.GetProperty(name)!.SetValue(instance, value);
            else
                type.GetField(name)!.SetValue(instance, value);
        }
        foreach (var program in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var diagnostics = new DiagnosticBag();
            var bound = new Binding.Binder(diagnostics).Bind(Parse(program));
            Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Errors));
            var capture = Assert.Single(bound.SymbolsById.Values.OfType<VariableSymbol>()
                .Where(symbol => symbol.Name == "v"));
            Assert.Equal("INT", capture.TypeName);
            Assert.False(capture.HasUnknownInferredType);
            var owner = Load(Compile(program).GeneratedCode);
            var integers = owner.Assembly.GetType("Calculator.Option`1")!.MakeGenericType(typeof(int));
            foreach (var present in new[] { true, false })
                foreach (var payload in new[] { int.MinValue, -1, 0, 7, int.MaxValue })
                {
                    var input = Activator.CreateInstance(integers)!;
                    Set(integers, input, "IsSome", present);
                    Set(integers, input, "Value", payload);
                    Assert.Equal(present ? payload : -1, owner.GetMethod("Probe")!.Invoke(null, [input]));
                }
            Assert.Equal(-1, owner.GetMethod("Probe")!.Invoke(null, [null]));
            if (inputType == "object")
            {
                var strings = integers.GetGenericTypeDefinition().MakeGenericType(typeof(string));
                var wrong = Activator.CreateInstance(strings)!;
                Set(strings, wrong, "IsSome", true);
                Set(strings, wrong, "Value", "not an integer");
                Assert.Equal(-1, owner.GetMethod("Probe")!.Invoke(null, [wrong]));
                Assert.Equal(-1, owner.GetMethod("Probe")!.Invoke(null, [new object()]));
            }
        }
    }

    [Fact]
    public void NativeNestedPropertyCapture_PreservesConstructedMemberTypesAndNullChecks()
    {
        const string source = """
            module Captures Calculator
              class Option<T>
                field bool:IsSome public
                field T?:Value public
              class Envelope<T>
                field T?:Inner public
              func Probe (object:value) → int
                !
                return match value
                  case Calculator.Envelope<Calculator.Option<int>> { Inner: { IsSome: true, Value: var v } } → v
                  case _ → -1
            """;
        foreach (var program in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var diagnostics = new DiagnosticBag();
            var bound = new Binding.Binder(diagnostics).Bind(Parse(program));
            Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Errors));
            Assert.Equal("INT", Assert.Single(bound.SymbolsById.Values.OfType<VariableSymbol>()
                .Where(symbol => symbol.Name == "v")).TypeName);
            var owner = Load(Compile(program).GeneratedCode);
            var option = owner.Assembly.GetType("Calculator.Option`1")!.MakeGenericType(typeof(int));
            var envelope = owner.Assembly.GetType("Calculator.Envelope`1")!.MakeGenericType(option);
            var outer = Activator.CreateInstance(envelope)!;
            var inner = Activator.CreateInstance(option)!;
            envelope.GetField("Inner")!.SetValue(outer, inner);
            foreach (var present in new[] { true, false })
                foreach (var payload in new[] { int.MinValue, 0, 7, int.MaxValue })
                {
                    option.GetField("IsSome")!.SetValue(inner, present);
                    option.GetField("Value")!.SetValue(inner, payload);
                    Assert.Equal(present ? payload : -1, owner.GetMethod("Probe")!.Invoke(null, [outer]));
                }
            envelope.GetField("Inner")!.SetValue(outer, null);
            Assert.Equal(-1, owner.GetMethod("Probe")!.Invoke(null, [outer]));
            foreach (var input in new[] { inner, new object(), null })
                Assert.Equal(-1, owner.GetMethod("Probe")!.Invoke(null, [input]));
        }
    }

    [Theory]
    [InlineData("string", "string?", "STRING?", "payload")]
    [InlineData("int?", "int?", "INT?", 7)]
    public void NativeNullablePropertyCapture_PreservesActualClosedPayloadType(
        string argument, string result, string capturedType, object payload)
    {
        var source = $$"""
            module Captures Calculator
              class Option<T>
                field T?:Value public
              func Probe (Calculator.Option<{{argument}}>:value) → {{result}}
                !
                return match value
                  case { Value: var v } → v
                  case _ → null
            """;
        foreach (var program in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var diagnostics = new DiagnosticBag();
            var bound = new Binding.Binder(diagnostics).Bind(Parse(program));
            Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Errors));
            Assert.Equal(capturedType, Assert.Single(bound.SymbolsById.Values.OfType<VariableSymbol>()
                .Where(symbol => symbol.Name == "v")).TypeName);
            var owner = Load(Compile(program).GeneratedCode);
            var closed = owner.Assembly.GetType("Calculator.Option`1")!
                .MakeGenericType(argument == "string" ? typeof(string) : typeof(int?));
            var input = Activator.CreateInstance(closed)!;
            foreach (var value in new[] { payload, null })
            {
                closed.GetField("Value")!.SetValue(input, value);
                Assert.Equal(value, owner.GetMethod("Probe")!.Invoke(null, [input]));
            }
            Assert.Null(owner.GetMethod("Probe")!.Invoke(null, [null]));
        }
    }

    [Fact]
    public void NativeTypedPropertyPayloadCapture_RejectsWrongRuntimePayloadTypesAndNulls()
    {
        const string source = """
            module Captures Calculator
              class Option<T>
                field bool:IsSome public
                field T?:Value public
              func Probe (object:value) → int
                !
                return match value
                  case Calculator.Option<object> { IsSome: true, Value: int v } → v
                  case _ → -1
            """;
        foreach (var program in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var owner = Load(Compile(program).GeneratedCode);
            var closed = owner.Assembly.GetType("Calculator.Option`1")!.MakeGenericType(typeof(object));
            var input = Activator.CreateInstance(closed)!;
            foreach (var present in new[] { true, false })
                foreach (var payload in new object?[] { int.MinValue, 0, int.MaxValue, "wrong", new object(), null })
                {
                    closed.GetField("IsSome")!.SetValue(input, present);
                    closed.GetField("Value")!.SetValue(input, payload);
                    Assert.Equal(present && payload is int value ? value : -1,
                        owner.GetMethod("Probe")!.Invoke(null, [input]));
                }
            Assert.Equal(-1, owner.GetMethod("Probe")!.Invoke(null, [null]));
        }
    }

    [Theory]
    [InlineData("Value: var v", "string", "int", "v")]
    [InlineData("Missing: var v", "int", "int", "v")]
    [InlineData("Value: true", "int", "int", "1")]
    public void NativePropertyCapture_RejectsWrongPayloadTypesAndUnknownMembers(
        string memberPattern, string argument, string result, string body)
    {
        var source = $$"""
            module Captures Calculator
              class Option<T>
                field T?:Value public
              func Probe (Calculator.Option<{{argument}}>:value) → {{result}}
                !
                return match value
                  case { {{memberPattern}} } → {{body}}
                  case _ → 0
            """;
        var compiled = Program.Compile(source, "bad-capture.calr", new CompilationOptions
        {
            EnableTypeChecking = true,
            StatusWriter = TextWriter.Null
        });
        Assert.True(compiled.HasErrors);
        Assert.Contains(compiled.Diagnostics.Errors, error =>
            error.Code is DiagnosticCode.TypeMismatch or DiagnosticCode.UndefinedReference);
    }

    [Fact]
    public void NativePropertyCapture_DoesNotAliasAnUnrelatedQualifiedType()
    {
        const string source = """
            module Captures Calculator
              class Option<T>
                field T?:Value public
              func Probe (object:value) → int
                !
                return match value
                  case Other.Option<int> { Value: var v } → v
                  case _ → 0
            """;
        var compiled = Program.Compile(source, "bad-qualified-capture.calr", new CompilationOptions
        {
            EnableTypeChecking = true,
            StatusWriter = TextWriter.Null
        });
        Assert.True(compiled.HasErrors);
        Assert.Contains(compiled.Diagnostics.Errors, error => error.Message.Contains(
            "Cannot resolve native property-pattern member 'Value' on type 'Other.Option", StringComparison.Ordinal));
    }

    [Fact]
    public void NullableGenericReference_RequiresAnActualNativeClassDeclaration()
        => Assert.Throws<ArgumentException>(() => new TypeChecking.NullableReferenceType(
            new TypeChecking.GenericInstanceType("Unresolved", [TypeChecking.PrimitiveType.Int])));

    [Theory]
    [InlineData("int", 1)]
    [InlineData("string", 0)]
    [InlineData("System.Int32 _", 1)]
    [InlineData("System.String _", 0)]
    [InlineData("int[]", 0)]
    public void NativeTypeOnlyPatterns_DoNotBecomeCatchAllBindings(string pattern, int expected)
        => AssertObservation($"let object:value = 7\nreturn match value\n  case {pattern} → 1\n  case _ → 0",
            expected.ToString());

    [Fact]
    public void NativeQualifiedGenericTypeDiscard_RoundTripsAsATypeTest()
    {
        const string source = """
            module PatternTests Calculator
              class Box<T>
                field T?:Value
              func Probe (object:value) → int
                !
                return match value
                  case Calculator.Box<int> _ → 1
                  case _ → 0
            """;
        foreach (var program in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var owner = Load(Compile(program).GeneratedCode);
            var definition = owner.Assembly.GetType("Calculator.Box`1")!;
            var probe = owner.GetMethod("Probe")!;
            Assert.Equal(1, probe.Invoke(null, [Activator.CreateInstance(definition.MakeGenericType(typeof(int)))]));
            Assert.Equal(0, probe.Invoke(null, [Activator.CreateInstance(definition.MakeGenericType(typeof(string)))]));
            Assert.Equal(0, probe.Invoke(null, [null]));
        }
    }

    [Fact]
    public void NativeTypePattern_PreservesEscapedScalarBinding()
        => AssertObservation("""
            let object:value = 7
            return match value
              case int @return when @return > 0 → @return
              case _ → -1
            """, "7");

    [Theory]
    [InlineData("{ Active true }")]
    [InlineData("{ Active: }")]
    [InlineData("{ Active: true")]
    [InlineData("Calculator.Box<i32> v")]
    [InlineData("{ Value: §VAR{v} }")]
    [InlineData("§PPROP §PMATCH{Value} §VAR{v}")]
    public void NativeCarrierPatterns_RejectMalformedPropertiesAndRetiredTypeAliases(string pattern)
    {
        var source = $"module Bad\n  func Probe (object:value) → int\n    !\n    return match value\n" +
            $"      case {pattern} → 1\n      case _ → 0";
        var diagnostics = new DiagnosticBag();
        _ = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.True(diagnostics.HasErrors);
    }

    [Fact]
    public void GotoCaseAndDefault_PreserveSwitchControlFlow()
        => AssertObservation("""
            var int:n = 0
            match 1
              case 1
                set n n + 1
                goto case 2
              case 2
                set n n + 2
                goto default
              case _
                set n n + 4
            return n
            """, "7");

    [Fact]
    public void Label_CanBeTheLastStatementInAnOwnedBlock()
    {
        var source = """
            module Labels
              func Probe () → void
                !
                done:
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var type = Load(Compile(candidate).GeneratedCode);
            Assert.Null(type.GetMethod("Probe")!.Invoke(null, null));
        }
    }

    [Theory]
    [InlineData(2, new[] { 0, 1 })]
    [InlineData(4, new[] { 0, 1, 2, 3, -1 })]
    public void YieldAndYieldBreak_ExerciseBothReachableIteratorBranches(int limit, int[] expected)
    {
        var source = """
            module Iterators
              func Probe (int:limit) → int
                !
                for i from 0 to 3
                  if i == limit
                    yield break
                  yield i
                yield -1
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var type = Load(Compile(candidate).GeneratedCode);
            var sequence = Assert.IsAssignableFrom<IEnumerable<int>>(type.GetMethod("Probe")!.Invoke(null, [limit]));
            Assert.Equal(expected, sequence.ToArray());
        }
    }

    [Fact]
    public void Yield_DefersItsOperandAndExecutesFinallyOnEarlyDisposal()
    {
        var (instrumentation, _, _) = EmitInstrumentation("""
            public static string Trace = "";
            private static int Next() { Trace += "Y"; return 1; }
            private static void Release() { Trace += "F"; }
            """);
        var source = $"module Iterators\n{instrumentation}" + """
              func Probe () → int
                ! mut
                try
                  yield Next()
                  yield Next()
                finally
                  Release()
            """;
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(Parse(source)) })
        {
            var type = Load(Compile(candidate).GeneratedCode);
            var trace = type.Assembly.GetTypes().Single(item => item.Name == "Instrumentation").GetField("Trace")!;
            var sequence = Assert.IsAssignableFrom<IEnumerable<int>>(type.GetMethod("Probe")!.Invoke(null, null));
            Assert.Equal("", trace.GetValue(null));
            var enumerator = sequence.GetEnumerator();
            Assert.Equal("", trace.GetValue(null));
            Assert.True(enumerator.MoveNext());
            Assert.Equal(1, enumerator.Current);
            Assert.Equal("Y", trace.GetValue(null));
            enumerator.Dispose();
            Assert.Equal("YF", trace.GetValue(null));
        }
    }

    [Fact]
    public void ReturnedMatch_RequiresExplicitReturnAndRetainsExpressionArms()
        => AssertObservation("""
            return match 2
              case 0 → 10
              case 2 → 20
              case _ → 30
            """, "20");

    [Fact]
    public void ElseOnlyIf_FixPreservesCommentRawPayloadAndFollowingSibling()
    {
        var payload = "/* raw\r\n  untouched bytes\r\n*/";
        var source = "module Decisions\n  func Probe (int:n) → int\n    !\n    var int:result = 0\n" +
            "    if n == 0\n      set result 1\n    else // keep explanation\n" +
            "      // keep inner comment\n      if n == 1\n" +
            $"        raw statement {Encoding.UTF8.GetByteCount(payload)}\n{payload}\n" +
            "        set result 2\n    set result result + 10\n    return result\n";
        var diagnostics = new DiagnosticBag();
        _ = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        var diagnostic = Assert.Single(diagnostics.DiagnosticsWithFixes,
            item => item.Message.Contains("else body containing only an if", StringComparison.Ordinal));
        var patch = new DiagnosticWithFix(diagnostic.Code, diagnostic.Message, diagnostic.Span,
            new SuggestedFix(diagnostic.Fix.Description, diagnostic.Fix.Edits, isSafeToApply: true));
        var fixedSource = DiagnosticFixes.Apply(source, source, "else-fix.calr", [patch], out var applied);
        Assert.Equal(diagnostic.Fix.Edits.Count, applied);
        Assert.Contains("// keep explanation", fixedSource);
        Assert.Contains("// keep inner comment", fixedSource);
        var tokens = new Lexer(fixedSource, new DiagnosticBag()).TokenizeAll();
        var rawToken = Assert.Single(tokens.Where(token => token.Value is RawCSharpFrame));
        Assert.Equal(payload, Assert.IsType<RawCSharpFrame>(rawToken.Value).Code);
        _ = Parse(fixedSource);
        AssertUnmarkedInteropRejected(fixedSource, 1);

        // The raw fixture is a byte-transport oracle, not admitted executable C#.
        var comment = CSharpSyntaxTree.ParseText(payload);
        Assert.Empty(comment.GetCompilationUnitRoot().Members);
        Assert.DoesNotContain(comment.GetDiagnostics(), item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var nativeSource = fixedSource.Remove(rawToken.Span.Start, rawToken.Span.Length);
        var type = Load(Compile(nativeSource).GeneratedCode);
        Assert.Equal(12, type.GetMethod("Probe")!.Invoke(null, [1]));
    }

    [Fact]
    public void NativeDo_PreservesOutParameterDefiniteAssignment()
    {
        var result = Compile("""
            module Migrated
              func Assign (out int:result) → void
                ! mut
                var int:i = 0
                do
                  set result i
                  set i i + 1
                while i < 2
            """);
        var type = Load(result.GeneratedCode);
        object?[] arguments = [null];
        type.GetMethod("Assign")!.Invoke(null, arguments);
        Assert.Equal(1, arguments[0]);
    }

    [Fact]
    public void NativeDo_OutParameterStillRequiresMutation()
    {
        const string source = """
            module Migrated
              func Assign (out int:result) → void
                !
                var int:i = 0
                do
                  set result i
                  set i i + 1
                while i < 2
            """;
        var parsed = Parse(source);
        foreach (var candidate in new[] { source, new CalorEmitter().Emit(parsed) })
        {
            _ = Parse(candidate);
            var result = Program.Compile(candidate, "out-mutation.calr", new CompilationOptions
            {
                EnableTypeChecking = true,
                EnforceEffects = true,
                StatusWriter = TextWriter.Null
            });
            Assert.True(result.HasErrors);
            Assert.Contains(result.Diagnostics.Errors, error => error.Code == DiagnosticCode.ForbiddenEffect
                && error.Message.Contains("'Assign'", StringComparison.Ordinal)
                && error.Message.Contains("'mut'", StringComparison.Ordinal));
            var type = Load(new CSharpEmitter().Emit(Parse(candidate)));
            object?[] arguments = [null];
            type.GetMethod("Assign")!.Invoke(null, arguments);
            Assert.Equal(1, arguments[0]);
        }
    }

    [Fact]
    public void EachDeconstruction_EvaluatesOnceAndDisposesOnContinueAndBreak()
        => AssertObservation("""
            var int:n = 0
            each k, v in Pairs()
              if k == 1
                continue
              set n n + v
              break
            return n
            """, "20:EABCD", """
            public static string Trace = "";
            private static System.Collections.Generic.IEnumerable<(int, int)> Pairs()
            {
                Trace += "E";
                return Enumerate();
            }
            private static System.Collections.Generic.IEnumerable<(int, int)> Enumerate()
            {
                Trace += "A";
                try
                {
                    Trace += "B"; yield return (1, 10);
                    Trace += "C"; yield return (2, 20);
                    Trace += "X"; yield return (3, 30);
                }
                finally { Trace += "D"; }
            }
            """, nativeMethods: """
              func Pairs private () → System.Collections.Generic.IEnumerable<(int, int)>
                set Instrumentation.Trace Instrumentation.Trace + "E"
                return Enumerate()
              func Enumerate private () → (int, int)
                set Instrumentation.Trace Instrumentation.Trace + "A"
                try
                  set Instrumentation.Trace Instrumentation.Trace + "B"
                  yield (1, 10)
                  set Instrumentation.Trace Instrumentation.Trace + "C"
                  yield (2, 20)
                  set Instrumentation.Trace Instrumentation.Trace + "X"
                  yield (3, 30)
                finally
                  set Instrumentation.Trace Instrumentation.Trace + "D"

            """);

    [Fact]
    public void EachDeconstruction_UsesCustomDeconstructAndDisposesOnNormalCompletion()
        => AssertObservation("""
            var int:n = 0
            each k, v in Pairs()
              if k == 1
                continue
              set n n + v
            return n
            """, "20:EABDCDF", """
            public static string Trace = "";
            private static System.Collections.Generic.IEnumerable<Pair> Pairs()
            {
                Trace += "E";
                return Enumerate();
            }
            private static System.Collections.Generic.IEnumerable<Pair> Enumerate()
            {
                Trace += "A";
                try
                {
                    Trace += "B"; yield return new Pair(1, 10);
                    Trace += "C"; yield return new Pair(2, 20);
                }
                finally { Trace += "F"; }
            }
            """, types: """
            public sealed class Pair
            {
                private readonly int key, value;
                public Pair(int key, int value) { this.key = key; this.value = value; }
                public void Deconstruct(out int key, out int value)
                {
                    Instrumentation.Trace += "D";
                    key = this.key;
                    value = this.value;
                }
            }
            """, declarations: """
              class Pair sealed
                field int:key private readonly
                field int:value private readonly
                ctor (int:key, int:value)
                  set this.key key
                  set this.value value
                func Deconstruct (out int:key, out int:value) → void
                  ! mut
                  set Instrumentation.Trace Instrumentation.Trace + "D"
                  set key this.key
                  set value this.value

            """, effectCodes: "mut,alloc", nativeMethods: """
              func Pairs private () → System.Collections.Generic.IEnumerable<Pair>
                set Instrumentation.Trace Instrumentation.Trace + "E"
                return Enumerate()
              func Enumerate private () → Pair
                set Instrumentation.Trace Instrumentation.Trace + "A"
                try
                  set Instrumentation.Trace Instrumentation.Trace + "B"
                  yield new Pair(1, 10)
                  set Instrumentation.Trace Instrumentation.Trace + "C"
                  yield new Pair(2, 20)
                finally
                  set Instrumentation.Trace Instrumentation.Trace + "F"

            """);

    [Fact]
    public void EachDeconstruction_DisposesWhenTheBodyThrows()
        => AssertObservation("""
            each k, v in Pairs()
              Fail()
            return 0
            """, "throws:InvalidOperationException:EABXF", """
            public static string Trace = "";
            private static void Fail()
            {
                Trace += "X";
                throw new System.InvalidOperationException();
            }
            private static System.Collections.Generic.IEnumerable<(int, int)> Pairs()
            {
                Trace += "E";
                return Enumerate();
            }
            private static System.Collections.Generic.IEnumerable<(int, int)> Enumerate()
            {
                Trace += "A";
                try { Trace += "B"; yield return (1, 10); }
                finally { Trace += "F"; }
            }
            """, effectCodes: "mut,throw,alloc", nativeMethods: """
              func Fail private () → void
                set Instrumentation.Trace Instrumentation.Trace + "X"
                throw new System.InvalidOperationException()
              func Pairs private () → System.Collections.Generic.IEnumerable<(int, int)>
                set Instrumentation.Trace Instrumentation.Trace + "E"
                return Enumerate()
              func Enumerate private () → (int, int)
                set Instrumentation.Trace Instrumentation.Trace + "A"
                try
                  set Instrumentation.Trace Instrumentation.Trace + "B"
                  yield (1, 10)
                finally
                  set Instrumentation.Trace Instrumentation.Trace + "F"

            """);

    [Fact]
    public void CanonicalFor_RoundTripRetainsDistinctSemanticsAndHeaderSpans()
    {
        var source = """
            module Loops
              func Run (int:n) → void
                !
                for i from 0 to n step 1
                  continue
                for j = 0; j < n; j = j + 1
                  break
            """;
        var module = Parse(source);
        var loops = module.Functions[0].Body.OfType<ForStatementNode>().ToArray();
        Assert.False(loops[0].ReevaluatesCondition);
        Assert.True(loops[1].ReevaluatesCondition);
        Assert.Equal("i", source.Substring(loops[0].VariableSpan.Start, loops[0].VariableSpan.Length));
        var emitted = new CalorEmitter().Emit(module);
        Assert.DoesNotContain('§', emitted);
        var reparsed = Parse(emitted).Functions[0].Body.OfType<ForStatementNode>().ToArray();
        Assert.False(reparsed[0].ReevaluatesCondition);
        Assert.True(reparsed[1].ReevaluatesCondition);
    }

    [Fact]
    public void NativeSet_EmitsAndRoundTripsWithoutLegacyStatementTags()
    {
        var source = """
            module Stores
              func Probe () → int
                !
                var int:n = 0
                set n n + 3
                return n
            """;
        var emitted = new CalorEmitter().Emit(Parse(source));
        Assert.Contains("set n (n + 3)", emitted);
        Assert.DoesNotContain('§', emitted);
        var type = Load(Compile(emitted).GeneratedCode);
        Assert.Equal(3, type.GetMethod("Probe")!.Invoke(null, null));
    }

    [Theory]
    [InlineData("§L{i:0:3:1}")]
    [InlineData("§WH true")]
    [InlineData("§DO")]
    [InlineData("§EACH{item:int} xs")]
    [InlineData("§EACHKV{k:v} xs")]
    [InlineData("for {old:i:0:3:1}")]
    public void RemovedLoopForms_AreErrorsNotCompatibility(string header)
    {
        var diagnostics = new DiagnosticBag();
        _ = new Parser(new Lexer($"module Bad\n  func Run (int[]:xs) → void\n    !\n    {header}\n      break",
            diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.True(diagnostics.HasErrors);
    }

    private static ModuleNode Parse(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Errors));
        return module;
    }

    private static CompilationResult Compile(string source)
    {
        _ = Parse(source);
        var result = Program.Compile(source, "canonical-controls.calr", new CompilationOptions
        {
            EnableTypeChecking = true,
            EnforceEffects = true,
            StatusWriter = TextWriter.Null
        });
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Errors) + "\n" + source);
        return result;
    }

    private static void AssertMissingEffect(string source, string caller, string effect)
    {
        _ = Parse(source);
        var result = Program.Compile(source, "missing-initializer-effect.calr", new CompilationOptions
        {
            EnableTypeChecking = true,
            EnforceEffects = true,
            StatusWriter = TextWriter.Null
        });
        Assert.True(result.HasErrors);
        Assert.Equal($"Function '{caller}' uses effect '{effect}' but does not declare it",
            Assert.Single(result.Diagnostics.Errors).Message);
        Assert.Equal(DiagnosticCode.ForbiddenEffect, result.Diagnostics.Errors.Single().Code);
        Assert.DoesNotContain(result.Diagnostics, error => error.Code == DiagnosticCode.UnknownExternalCall
            || error.Message.Contains("'unknown'", StringComparison.Ordinal));
    }

    private static void AssertInitializationUnknown(string source)
    {
        _ = Parse(source);
        var result = Program.Compile(source, "unproved-initializer.calr", new CompilationOptions
        {
            EnableTypeChecking = true,
            EnforceEffects = true,
            StatusWriter = TextWriter.Null
        });
        Assert.True(result.HasErrors);
        AssertUnknownInitialization(result.Diagnostics);
    }

    private static void AssertUnknownInitialization(DiagnosticBag diagnostics)
    {
        Assert.Contains(diagnostics, error => error.Code == DiagnosticCode.UnknownExternalCall
            && error.Message.Contains("Holder..cctor", StringComparison.Ordinal));
        Assert.Contains(diagnostics.Errors, error => error.Code == DiagnosticCode.ForbiddenEffect
            && error.Message.Contains("'Probe'", StringComparison.Ordinal)
            && error.Message.Contains("'unknown'", StringComparison.Ordinal));
    }

    private static void AssertUnmarkedInteropRejected(string source, int frames)
    {
        var result = Program.Compile(source, "canonical-controls.calr", new CompilationOptions
        {
            EnableTypeChecking = true,
            EnforceEffects = true,
            StatusWriter = TextWriter.Null
        });
        Assert.True(result.HasErrors);
        Assert.Equal(frames, result.Diagnostics.Errors.Count());
        Assert.All(result.Diagnostics.Errors,
            diagnostic => Assert.Equal(DiagnosticCode.InvalidCSharpInteropReason, diagnostic.Code));
    }

    private static void AssertObservation(string body, string expected, string members = "",
        string overflow = "checked", string types = "", string? effectCodes = null, string declarations = "",
        string? nativeMethods = null)
    {
        var (support, helperEffects, originalMethods) = EmitInstrumentation(
            members, nativeMethods == null ? types : "", nativeMethods);
        effectCodes ??= members.Length == 0 ? null : "mut";
        // Native instrumentation exposes effects that its old raw bodies hid.
        var requiredEffects = (effectCodes?.Split(',') ?? []).Concat(helperEffects).Distinct().ToArray();
        var effects = requiredEffects.Length == 0 ? "    !\n" : $"    ! {string.Join(",", requiredEffects)}\n";
        var source = $"module Migrated overflow {overflow}\n{support}{declarations}  func Probe () → int\n{effects}" +
            string.Join("\n", body.Split('\n').Select(line => "    " + line));
        AssertObservationSource(source, expected, originalMethods, types);
        var emitted = new CalorEmitter().Emit(Parse(source));
        AssertObservationSource(emitted, expected, originalMethods, types);
    }

    private static void AssertObservationSource(string source, string expected,
        MethodDeclarationSyntax[] originalMethods, string originalTypes)
    {
        var result = Compile(source);
        AssertGeneratedObservation(result.GeneratedCode, expected);
        if (originalMethods.Length == 0)
            return;
        var originalByName = originalMethods.ToDictionary(method => method.Identifier.ValueText);
        var generated = CSharpSyntaxTree.ParseText(result.GeneratedCode).GetRoot();
        var helpers = generated.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(method => originalByName.ContainsKey(method.Identifier.ValueText)).ToArray();
        Assert.Equal(originalMethods.Length, helpers.Length);
        // Hold the generated control body fixed while restoring the original C# helpers.
        var original = generated.ReplaceNodes(helpers,
            (method, _) => originalByName[method.Identifier.ValueText]);
        var types = CSharpSyntaxTree.ParseText(originalTypes).GetRoot()
            .DescendantNodes().OfType<ClassDeclarationSyntax>().ToDictionary(type => type.Identifier.ValueText);
        var supportingTypes = original.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Where(type => types.ContainsKey(type.Identifier.ValueText)).ToArray();
        Assert.Equal(types.Count, supportingTypes.Length);
        original = original.ReplaceNodes(supportingTypes, (type, _) => types[type.Identifier.ValueText]);
        AssertGeneratedObservation(original.ToFullString(), expected);
    }

    private static void AssertGeneratedObservation(string code, string expected)
    {
        var type = Load(code);
        string observed;
        try
        {
            observed = type.GetMethod("Probe")!.Invoke(null, null)!.ToString()!;
        }
        catch (TargetInvocationException exception)
        {
            observed = "throws:" + exception.InnerException!.GetType().Name;
        }
        var instrumentation = type.Assembly.GetTypes().SingleOrDefault(candidate => candidate.Name == "Instrumentation");
        var trace = instrumentation?.GetField("Trace")?.GetValue(null) as string;
        Assert.Equal(expected, observed + (string.IsNullOrEmpty(trace) ? "" : ":" + trace));
    }

    private static (string Source, string[] Effects, MethodDeclarationSyntax[] OriginalMethods) EmitInstrumentation(
        string members, string types = "", string? nativeMethods = null)
    {
        if (members.Length == 0 && types.Length == 0)
            return ("", [], []);
        var source = CSharpSyntaxTree.ParseText("class Helpers {\n" + members + "\n}")
            .GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single();
        Assert.All(source.Members.OfType<MethodDeclarationSyntax>(), method =>
        {
            Assert.Empty(method.AttributeLists);
            Assert.Null(method.TypeParameterList);
            Assert.DoesNotContain(method.Modifiers, modifier => modifier.IsKind(SyntaxKind.AsyncKeyword));
        });
        var fields = source.Members.OfType<FieldDeclarationSyntax>().ToArray();
        var fieldNames = fields.SelectMany(field => field.Declaration.Variables)
            .Select(variable => variable.Identifier.Text).ToHashSet(StringComparer.Ordinal);
        var methods = new List<MethodDeclarationSyntax>();
        foreach (var method in source.Members.OfType<MethodDeclarationSyntax>())
        {
            var body = method.Body!;
            var qualified = body.ReplaceNodes(body.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(identifier => fieldNames.Contains(identifier.Identifier.Text)),
                (identifier, _) => SyntaxFactory.ParseExpression("Instrumentation." + identifier.Identifier.Text)
                    .WithTriviaFrom(identifier));
            methods.Add(method.WithBody(qualified).NormalizeWhitespace());
        }
        var original = "public static class Instrumentation {\n" +
            string.Concat(fields.Select(field => field.ToFullString())) + "\n}\n" +
            (nativeMethods == null ? "public static class Helpers {\n" +
                string.Join("\n", methods.Select(method => method.ToFullString())) + "\n}\n" : "") + types;
        var conversion = new CSharpToCalorConverter().Convert(original);
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        Assert.Empty(conversion.Losses);
        var converted = Assert.IsType<ModuleNode>(conversion.Ast);
        var helpers = nativeMethods == null
            ? Assert.Single(converted.Classes, type => type.Name == "Helpers") : null;
        if (helpers != null)
            Assert.Empty(helpers.InteropBlocks);
        var functions = helpers == null ? Parse("module Supporting\n" + nativeMethods).Functions.ToArray()
            : helpers.Methods.Select(method => new FunctionNode(
                method.Span, method.Id, method.Name, method.Visibility, method.Parameters,
                method.Output, method.Effects, method.Body, method.Attributes)).ToArray();
        Assert.Equal(methods.Select(method => method.Identifier.ValueText).Order(),
            functions.Select(function => function.Name).Order());
        var supporting = converted.With(update =>
        {
            update.Classes = converted.Classes.Where(type => type != helpers).ToArray();
            update.Functions = functions;
            update.Items = converted.Items.Count == 0 ? []
                : converted.Items.Where(item => item != helpers).Concat(functions).ToArray();
        });
        var emitted = new CalorEmitter().Emit(supporting);
        Assert.StartsWith("module ", emitted);
        Assert.DoesNotContain(new Lexer(emitted, new DiagnosticBag()).TokenizeAll(),
            token => token.Value is RawCSharpFrame);
        return (emitted[(emitted.IndexOf('\n') + 1)..], functions
            .SelectMany(function => function.Effects?.Effects
                .SelectMany(effect => effect.Value.Split(',')
                    .Select(value => EffectCodes.ToCompact(effect.Key, value.Trim())))
                ?? Enumerable.Empty<string>())
            .Distinct().ToArray(), methods.ToArray());
    }

    private static Type Load(string code, IEnumerable<string>? preprocessorSymbols = null)
        => LoadAssembly(code, preprocessorSymbols).GetTypes()
            .Single(type => type.GetMethod("Probe") != null || type.GetMethod("Assign") != null);

    private static Assembly LoadAssembly(string code, IEnumerable<string>? preprocessorSymbols = null,
        bool rejectUnreachable = false)
    {
        var compilation = CSharpCompilation.Create("CanonicalControls_" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(code, CSharpParseOptions.Default
                .WithPreprocessorSymbols(preprocessorSymbols ?? []))], GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true,
                specificDiagnosticOptions: rejectUnreachable
                    ? new Dictionary<string, ReportDiagnostic> { ["CS0162"] = ReportDiagnostic.Error } : null));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics) + "\n" + code);
        return Assembly.Load(image.ToArray());
    }
}
