using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Migration;
using Calor.Compiler.Parsing;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1173 — the C# → Calor converter used to infer its <c>§E</c> rows with a walker
/// maintained beside the emitter, and the two drifted: the emitter wrote a body the
/// walker never visited, the row said pure, and compiling that output reported
/// Calor0410 against code the converter itself had just written.
///
/// <para>The rows are now derived from the compiler's own effect inference, run over
/// the Calor that actually ships. These tests are the guard: each case is a construct
/// the old walker did not visit, and the assertion is not "the row contains alloc" but
/// "compiling the converter's output reports no Calor0410" — the property that was
/// broken, stated as the thing that must hold.</para>
/// </summary>
public class Issue1173ConverterEffectRowTests
{
    [Fact]
    public void ReparsedRows_ReturnToTheirExactEmittedDeclarations()
    {
        var conversion = Convert(
            """
            using System;
            using System.Collections.Generic;
            public class Left
            {
                public int Work(int value) => value;
                public int Work(List<int> values) { values.Add(1); return values.Count; }
                public void Echo() { Console.WriteLine("done"); }
                public int Last() => 7;
            }
            public class Right
            {
                public object Work() => new object();
                public int Last() => 9;
            }
            """);
        var reparsed = Parse(conversion.CalorSource!);
        Assert.Contains("func Work (", conversion.CalorSource);
        foreach (var module in new[] { conversion.Ast!, reparsed })
        {
            var left = Assert.Single(module.Classes.Where(cls => cls.Name == "Left"));
            var right = Assert.Single(module.Classes.Where(cls => cls.Name == "Right"));
            var pureOverload = Assert.Single(left.Methods.Where(method =>
                method.Name == "Work" && TypeMapper.CalorToCSharp(method.Parameters[0].TypeName) == "int"));
            var mutatingOverload = Assert.Single(left.Methods.Where(method =>
                method.Name == "Work" && method != pureOverload));
            Assert.Empty(EffectEnforcementPass.GetDeclaredEffects(pureOverload.Effects).Effects);
            Assert.Equal("mut", EffectEnforcementPass.GetDeclaredEffects(mutatingOverload.Effects).ToDisplayString());
            Assert.Equal("cw", EffectEnforcementPass.GetDeclaredEffects(
                Assert.Single(left.Methods.Where(method => method.Name == "Echo")).Effects).ToDisplayString());
            Assert.Equal("alloc", EffectEnforcementPass.GetDeclaredEffects(
                Assert.Single(right.Methods.Where(method => method.Name == "Work")).Effects).ToDisplayString());
            Assert.All(new[] { left, right }, cls => Assert.Empty(EffectEnforcementPass.GetDeclaredEffects(
                Assert.Single(cls.Methods.Where(method => method.Name == "Last")).Effects).Effects));
        }
        Assert.NotEqual(conversion.Ast!.Classes[0].Methods[0].Id, reparsed.Classes[0].Methods[0].Id);
        Assert.Empty(EffectErrors(conversion.CalorSource!));
        var stripped = string.Join("\n", conversion.CalorSource!.Split('\n')
            .Select(line => line.TrimStart().StartsWith("! ", StringComparison.Ordinal)
                ? line[..(line.Length - line.TrimStart().Length)] + "!" : line));
        Assert.NotEmpty(EffectErrors(stripped));
    }

    [Fact]
    public void ReorderedNamespaceScopes_DoNotExchangeSameNamedMethodRows()
    {
        // 0.30: a native module carries one namespace, so two namespaces convert as a
        // project split (one module per namespace); same-named Worker.Run methods must still
        // keep their own rows.
        var project = new CSharpToCalorConverter(new ConversionOptions
        {
            ModuleName = "Issue1173",
            AutoGenerateIds = true
        }).ConvertProject(
            """
            using System.Collections.Generic;
            namespace Outer
            {
                public class Worker
                {
                    public void Run(List<int> values) { }
                }
            }
            namespace Outer.Inner
            {
                public class Worker
                {
                    public void Run(List<int> values) { values.Add(1); }
                }
            }
            """);
        Assert.True(project.Success, string.Join("\n", project.Outputs.SelectMany(output => output.Conversion.Issues)));
        Assert.True(project.IsSplit);
        Assert.Equal(2, project.Outputs.Count);
        foreach (var output in project.Outputs)
        {
            var conversion = output.Conversion;
            Assert.Empty(conversion.Losses);
            foreach (var module in new[] { conversion.Ast!, Parse(conversion.CalorSource!) })
            {
                var cls = Assert.Single(module.Classes);
                var scope = Assert.Single(module.NamespaceScopes.Where(scope => scope.Id == cls.NamespaceScopeId));
                var row = EffectEnforcementPass.GetDeclaredEffects(Assert.Single(cls.Methods).Effects);
                if (scope.FullName == "Outer.Inner")
                    Assert.Equal("mut", row.ToDisplayString());
                else
                {
                    Assert.Equal("Outer", scope.FullName);
                    Assert.Empty(row.Effects);
                }
            }
            Assert.Empty(EffectErrors(conversion.CalorSource!));
        }
    }

    public static TheoryData<string, string, string, string> UnderDeclaredConstructs => new()
    {
        {
            "foreach over a collection the loop itself allocates",
            """
            using System.Collections.Generic;
            public class C
            {
                public int Run()
                {
                    int total = 0;
                    foreach (var x in new List<int> { 1, 2 }) total += x;
                    return total;
                }
            }
            """,
            "Run",
            "alloc"
        },
        // 0.30: strict inference finds an uncontracted call in the next body
        // (MemoryStream.Dispose), so the converter declares ! unknown, which admits
        // the alloc it performs. `new object()` reaches the System.Object() contract.
        {
            "a §USE resource expression",
            """
            using System.IO;
            public class C
            {
                public void Run() { using (var stream = new MemoryStream()) { } }
            }
            """,
            "Run",
            "unknown"
        },
        {
            "a lambda body",
            """
            using System;
            public class C
            {
                public Func<object> Run() => () => new object();
            }
            """,
            "Run",
            "alloc"
        },
        {
            "a mutating call on a collection parameter",
            """
            using System.Collections.Generic;
            public class C
            {
                public void Run(List<int> values) { values.Add(1); }
            }
            """,
            "Run",
            "mut"
        },
        {
            "an effect reached only through a call to a sibling method",
            """
            public class C
            {
                private readonly V _value = new V();
                public void Run() { Mutate(1); }
                private void Mutate(int n) { _value.X = n; }
            }
            public class V { public int X; }
            """,
            "Run",
            "mut"
        },
    };

    [Theory]
    [MemberData(nameof(UnderDeclaredConstructs))]
    public void ConvertedCode_DeclaresTheEffectsItsOwnBodyPerforms(
        string description,
        string csharp,
        string declaration,
        string expectedCode)
    {
        var conversion = Convert(csharp);

        // The row on THE declaration under test, read off the AST rather than searched
        // for in the module text: the sibling-call case has a callee that carries the
        // same code, so a text search would pass on the callee's row even when nothing
        // propagated to the caller — which is the only thing that case exists to pin.
        Assert.Contains(
            expectedCode,
            RowOf(conversion, declaration).Split(',').Select(code => code.Trim()));

        Assert.Empty(EffectErrors(conversion.CalorSource!).Select(d => $"{description}: {d.Message}"));
    }

    /// <summary>
    /// The compact <c>§E</c> codes on the named method of the converted module, as the
    /// emitter would write them.
    /// </summary>
    private static string RowOf(ConversionResult conversion, string methodName)
    {
        var method = CallGraphAnalysis.EnumerateClasses(conversion.Ast!)
            .SelectMany(CallGraphAnalysis.EnumerateMethods)
            .Single(m => m.Name == methodName);
        return string.Join(
            ",",
            EffectEnforcementPass.GetDeclaredEffects(method.Effects).Effects
                .Select(e => EffectCodes.ToCompact(e.Kind, e.Value)));
    }

    /// <summary>
    /// The reason synthesis runs on the RE-PARSED text rather than on the tree in
    /// hand: the emitter desugars a method chain into <c>§B</c> temporaries, so an
    /// effect charged through a chained call is not visible on the pre-emit tree.
    /// This case regressed exactly that way during development.
    /// </summary>
    [Fact]
    public void ChainedCalls_AreCoveredBecauseTheRowComesFromTheEmittedText()
    {
        var conversion = Convert(
            """
            public class C
            {
                private readonly V _value = new V();
                public void Run()
                {
                    _value.Wrap().Set(1);
                }
            }
            public class V
            {
                public int X;
                public V Wrap() { return this; }
                public void Set(int n) { X = n; }
            }
            """);

        Assert.DoesNotContain("let _chain", conversion.CalorSource!);
        Assert.Contains(".Set", conversion.CalorSource!);
        Assert.Empty(EffectErrors(conversion.CalorSource!).Select(d => d.Message));
    }

    /// <summary>
    /// Synthesising a truthful row on an implementing method must not trade
    /// Calor0410 for Calor0421 — an implementation may not broaden the interface's
    /// row, so the interface member is widened in the same round.
    /// </summary>
    [Fact]
    public void InterfaceMembers_AreWidenedWithTheirImplementations()
    {
        var conversion = Convert(
            """
            public interface IRunner { object Run(); }
            public class Runner : IRunner
            {
                public object Run() { return new object(); }
            }
            """);

        Assert.Empty(
            Compile(conversion.CalorSource!).Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.Message));
    }

    /// <summary>
    /// The same for overrides (Calor0420): a base method's row must cover every
    /// override's.
    /// </summary>
    [Fact]
    public void BaseMethods_AreWidenedWithTheirOverrides()
    {
        var conversion = Convert(
            """
            public class Base { public virtual object Run() { return null; } }
            public class Derived : Base
            {
                public override object Run() { return new object(); }
            }
            """);

        Assert.Empty(
            Compile(conversion.CalorSource!).Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.Message));
    }

    /// <summary>
    /// A pure body still gets no row: synthesis adds what inference charges and
    /// nothing else, so <c>§E</c> does not appear on declarations that need none.
    /// </summary>
    [Fact]
    public void PureBodies_KeepNoRow()
    {
        var conversion = Convert(
            """
            public class C
            {
                public int Add(int left, int right) { return left + right; }
            }
            """);

        Assert.DoesNotMatch(@"(?m)^\s*! \S", conversion.CalorSource!);
    }

    /// <summary>
    /// The row synthesiser is the inverse of the checker, so a row it writes must
    /// read back as the set it was built from — this is the property that makes the
    /// two unable to disagree.
    /// </summary>
    [Fact]
    public void SynthesizedRows_ReadBackAsTheSetTheyWereBuiltFrom()
    {
        var module = Parse(
            """
            module RoundTrip RoundTrip block
              func Run () → void
                !
                let buffer = new List<int>()
                Console.WriteLine("done")
            """);

        Assert.True(EffectEnforcementPass.SynthesizeDeclaredRows(module));

        var function = Assert.Single(module.Functions);
        var declared = EffectEnforcementPass.GetDeclaredEffects(function.Effects);
        Assert.Equal("cw, alloc", declared.ToDisplayString());

        // And what it wrote survives the text round trip unchanged.
        var emitted = new CalorEmitter(new ConversionContext()).Emit(module);
        var reparsed = Parse(emitted);
        Assert.Equal(
            declared.ToDisplayString(),
            EffectEnforcementPass.GetDeclaredEffects(
                Assert.Single(reparsed.Functions).Effects).ToDisplayString());
    }

    /// <summary>
    /// Synthesis only ever widens. A row an author already wrote keeps every code it
    /// had, so running the synthesiser over hand-written Calor cannot narrow a
    /// declaration.
    /// </summary>
    [Fact]
    public void SynthesisWidensAndNeverNarrows()
    {
        var module = Parse(
            """
            module Widen Widen block
              func Run () → void
                ! fs:w
                Console.WriteLine("done")
            """);

        EffectEnforcementPass.SynthesizeDeclaredRows(module);

        var declared = EffectEnforcementPass.GetDeclaredEffects(
            Assert.Single(module.Functions).Effects);
        Assert.Equal("cw, fs:w", declared.ToDisplayString());
    }

    /// <summary>
    /// The rows are a DIAGNOSTIC surface and nothing else: effect codes erase at
    /// codegen, so stripping every <c>§E</c> from converted output must produce the
    /// same C#. Without this, synthesis could change what converted code MEANS and the
    /// only evidence would be that the tests happened to still pass.
    /// </summary>
    [Fact]
    public void EffectRows_DoNotChangeGeneratedCode()
    {
        var conversion = Convert(
            """
            using System.Collections.Generic;
            using System.IO;
            public class C
            {
                public int Run(List<int> values)
                {
                    values.Add(1);
                    using (var stream = new MemoryStream()) { }
                    var total = 0;
                    foreach (var x in new List<int> { 1, 2 }) total += x;
                    return total;
                }
            }
            """);

        Assert.Matches(@"(?m)^\s*! \S", conversion.CalorSource!);
        var stripped = string.Join(
            "\n",
            conversion.CalorSource!.Split('\n')
                .Select(line => line.TrimStart().StartsWith("! ", StringComparison.Ordinal)
                    ? line[..(line.Length - line.TrimStart().Length)] + "!" : line));

        // Enforcement OFF on both sides: the question here is what the rows do to
        // CODEGEN, and leaving it on would compare "the C# for the stripped module"
        // against nothing at all, since the stripped module fails Calor0410 and an
        // effect error stops code generation.
        Assert.Equal(
            CompileWithoutEffects(stripped).GeneratedCode,
            CompileWithoutEffects(conversion.CalorSource!).GeneratedCode);
    }

    /// <summary>
    /// Conversion runs in parallel — <c>ProjectMigrator</c> fans out under a semaphore,
    /// the round-trip harness under <c>Parallel.ForEachAsync</c> — and synthesis rents a
    /// pooled <see cref="EffectResolver"/>, whose memoisation is not thread-safe. Same
    /// input, converted concurrently, must give the same rows as converting it serially.
    /// </summary>
    [Fact]
    public void ParallelConversion_ProducesTheSameRowsAsSerialConversion()
    {
        const string csharp =
            """
            using System.Collections.Generic;
            public class C
            {
                public List<int> Make() { return new List<int> { 1 }; }
                public void Fill(List<int> values) { values.Add(2); }
            }
            """;

        var expected = Convert(csharp).CalorSource;

        var actual = new string?[32];
        Parallel.For(0, actual.Length, i => actual[i] = Convert(csharp).CalorSource);

        Assert.All(actual, source => Assert.Equal(expected, source));
    }

    [Theory]
    [InlineData("private", false)]
    [InlineData("private", true)]
    [InlineData("internal", false)]
    [InlineData("internal", true)]
    public void ConvertedNonPublicBodiesOmitOwnRowsButStillChargeThePublicBoundary(string visibility, bool isStatic)
    {
        var conversion = new CSharpToCalorConverter().Convert($$"""
            using System;
            public {{(isStatic ? "static " : "")}}class Probe
            {
                public {{(isStatic ? "static " : "")}}void Run() { Emit(); }
                {{visibility}} {{(isStatic ? "static " : "")}}void Emit() { Console.WriteLine(1); }
            }
            """);
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        Assert.Empty(conversion.Losses);
        foreach (var module in new[] { conversion.Ast!, Parse(conversion.CalorSource!) })
        {
            var methods = Assert.Single(module.Classes).Methods;
            Assert.Null(Assert.Single(methods.Where(method => method.Name == "Emit")).Effects);
            Assert.Equal("cw", EffectEnforcementPass.GetDeclaredEffects(
                Assert.Single(methods.Where(method => method.Name == "Run")).Effects).ToDisplayString());
        }
        var reparsed = Parse(conversion.CalorSource!);
        var boundary = Assert.Single(reparsed.Classes.Single().Methods.Where(method => method.Name == "Run"));
        boundary.Effects = new EffectsNode(boundary.Effects!.Span, new Dictionary<string, string>());
        var pureBoundary = new CalorEmitter().Emit(reparsed);
        foreach (var typing in new[] { false, true })
        {
            var options = new CompilationOptions
            {
                EnableTypeChecking = typing, EnforceEffects = true, StrictEffects = true,
                UnknownCallPolicy = UnknownCallPolicy.Strict, VerifyContracts = false
            };
            var compiled = Program.Compile(conversion.CalorSource!, null, options);
            Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
            var refused = Program.Compile(pureBoundary, null, options);
            Assert.Contains(refused.Diagnostics.Errors, diagnostic =>
                diagnostic.Code == DiagnosticCode.ForbiddenEffect
                && diagnostic.Message.Contains("'cw'", StringComparison.Ordinal));
            Assert.Empty(refused.GeneratedCode);
        }
    }

    [Theory]
    [InlineData("private", false)]
    [InlineData("internal", false)]
    [InlineData("private", true)]
    [InlineData("internal", true)]
    public void OmittingConvertedOwnRowsRetainsHigherOrderContracts(string visibility, bool returnsCallback)
    {
        var conversion = new CSharpToCalorConverter().Convert($$"""
            #nullable enable
            using System;
            public static class Probe
            {
                {{visibility}} static {{(returnsCallback
                    ? "Action Helper() { return () => Console.WriteLine(1); }"
                    : "void Helper(Action callback) { callback(); }")}}
                public static void Run() { {{(returnsCallback
                    ? "Helper()();"
                    : "Helper(() => Console.WriteLine(1));")}} }
            }
            """);
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        Assert.Empty(conversion.Losses);
        foreach (var module in new[] { conversion.Ast!, Parse(conversion.CalorSource!) })
        {
            var methods = Assert.Single(module.Classes).Methods;
            var helper = Assert.Single(methods.Where(method => method.Name == "Helper"));
            Assert.Null(helper.Effects);
            if (returnsCallback)
                Assert.Equal("cw", EffectEnforcementPass.GetDeclaredEffects(helper.Output!.Row).ToDisplayString());
            else
            {
                Assert.Single(helper.EffectParameters);
                Assert.Single(Assert.Single(helper.Parameters).Row!.EffectVariables);
            }
            Assert.Contains("cw", EffectEnforcementPass.GetDeclaredEffects(
                Assert.Single(methods.Where(method => method.Name == "Run")).Effects).ToDisplayString());
        }
        foreach (var typing in new[] { false, true })
        {
            var compiled = Program.Compile(conversion.CalorSource!, null, new CompilationOptions
            {
                EnableTypeChecking = typing, StrictEffects = true,
                UnknownCallPolicy = UnknownCallPolicy.Strict, VerifyContracts = false
            });
            Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
        }
    }

    [Fact]
    public void ConvertedInternalAbstractMembersRetainTheirBoundaryRow()
    {
        var conversion = Convert(
            """
            public abstract class Probe { internal abstract void Emit(); }
            public class Implementation : Probe
            {
                internal override void Emit() { System.Console.WriteLine(1); }
            }
            """);
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        Assert.Empty(conversion.Losses);
        foreach (var module in new[] { conversion.Ast!, Parse(conversion.CalorSource!) })
        {
            var method = Assert.Single(module.Classes.Single(cls => cls.Name == "Probe").Methods);
            Assert.True(method.IsAbstract);
            Assert.Equal("cw", EffectEnforcementPass.GetDeclaredEffects(method.Effects).ToDisplayString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConvertedRowlessHelpersDoNotCertifyUnknownCallsOrOpenVirtualSlots(bool virtualSlot)
    {
        var conversion = new CSharpToCalorConverter(new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy, ValidateRoundTripCSharp = false
        }).Convert(virtualSlot ? """
            public class Probe
            {
                internal virtual int Read() => 1;
                public int Run() => Read();
            }
            """ : """
            #nullable enable
            public class Probe
            {
                private static int Swap(int value) => System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value);
                public static int Run(int value) => Swap(value);
            }
            """);
        // 0.30: neither the uncontracted call (Object.Equals is contracted again, so the
        // non-virtual case now calls BinaryPrimitives.ReverseEndianness) nor the open virtual
        // slot is certified. The converter declares ! unknown on the public caller and on a
        // non-public body that itself calls the uncontracted API, and the output compiles.
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        foreach (var module in new[] { conversion.Ast!, Parse(conversion.CalorSource!) })
        {
            var methods = module.Classes.Single().Methods;
            var helper = Assert.Single(methods.Where(method => method.Visibility is Visibility.Private or Visibility.Internal));
            if (virtualSlot)
                Assert.Null(helper.Effects);
            else
                Assert.True(EffectEnforcementPass.GetDeclaredEffects(helper.Effects).IsUnknown, conversion.CalorSource);
            Assert.True(EffectEnforcementPass.GetDeclaredEffects(
                Assert.Single(methods.Where(method => method.Name == "Run")).Effects).IsUnknown, conversion.CalorSource);
        }
        foreach (var typing in new[] { false, true })
        {
            var compiled = Program.Compile(conversion.CalorSource!, null, new CompilationOptions
            {
                EnableTypeChecking = typing, StrictEffects = true,
                UnknownCallPolicy = UnknownCallPolicy.Strict, VerifyContracts = false
            });
            Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics) + "\n" + conversion.CalorSource);
        }
    }

    // #1647: MediatR's RequestPostProcessorBehavior takes a RequestHandlerDelegate declared in
    // another file. Synthesis only saw the module, wrote no row, and the project build then
    // rejected the parameter with Calor0407.
    [Fact]
    public void CallbackParameterOfDelegateDeclaredInAnotherFile_GetsUnknownRow()
    {
        const string sibling = "namespace Lib; public delegate System.Threading.Tasks.Task<T> Next<T>();";
        const string source = """
            namespace Lib;
            public class Behavior
            {
                public async System.Threading.Tasks.Task<int> Handle(Next<int> next) => await next();
                public void Chain(params System.Action<int>[] rest) { }
            }
            """;
        string ConvertWith(params Microsoft.CodeAnalysis.SyntaxTree[] siblings)
        {
            var conversion = new CSharpToCalorConverter(new ConversionOptions
            {
                AdditionalSemanticSyntaxTrees = siblings,
                // As project migration does: the generated files are validated together.
                ValidateRoundTripCSharp = false,
            }).Convert(source, "Behavior.cs");
            Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
            return conversion.CalorSource!;
        }

        var withSibling = ConvertWith(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(sibling,
                new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview), "Next.cs"));
        Assert.True(withSibling.Contains("Next<int>:next ! unknown", StringComparison.Ordinal), withSibling);
        // Serilog's FallbackChain: the build binder treats a params array of delegates as a callback.
        Assert.True(withSibling.Contains("[]:rest ! unknown", StringComparison.Ordinal), withSibling);
        Assert.DoesNotContain("! unknown", ConvertWith().Split('\n').Single(line => line.Contains(":next")));
    }

    private static ConversionResult Convert(string csharp)
    {
        var conversion = new CSharpToCalorConverter(new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy,
            ModuleName = "Issue1173",
            AutoGenerateIds = true,
            ValidateRoundTripCSharp = false
        }).Convert(csharp);

        Assert.True(
            conversion.Success,
            string.Join("; ", conversion.Issues.Select(issue => issue.Message)));
        Assert.NotNull(conversion.CalorSource);
        Assert.DoesNotContain(conversion.Issues, issue => issue.Feature == "effect-row-synthesis");
        return conversion;
    }

    private static CompilationResult CompileWithoutEffects(string calorSource)
        => Program.Compile(calorSource, null, new CompilationOptions
        {
            DeferGeneratedOutputValidation = true,
            EnforceEffects = false,
            UnknownCallPolicy = UnknownCallPolicy.Permissive
        });

    private static CompilationResult Compile(string calorSource)
        => Program.Compile(calorSource, null, new CompilationOptions
        {
            DeferGeneratedOutputValidation = true,
            EnforceEffects = true,
            UnknownCallPolicy = UnknownCallPolicy.Permissive
        });

    private static IReadOnlyList<Diagnostic> EffectErrors(string calorSource)
        => Compile(calorSource).Diagnostics
            .Where(d => d.Code == DiagnosticCode.ForbiddenEffect
                && d.Severity == DiagnosticSeverity.Error)
            .ToList();

    private static ModuleNode Parse(string source)
    {
        var diagnostics = new DiagnosticBag();
        var lexer = new Lexer(source, diagnostics);
        var module = new Parser(lexer.TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(
            diagnostics.HasErrors,
            string.Join(Environment.NewLine, diagnostics.Select(d => d.ToString())));
        return module;
    }
    /// <summary>
    /// #1647 (Serilog DepthLimiter): a native part of a partial class whose type is also
    /// declared in another file and has a static initializer. The converter checks the file
    /// alone, where the type looks closed, but a multi-file build keeps it open, so the
    /// native part must declare its static-initialization row unknown.
    /// </summary>
    [Fact]
    public void PartialClassInitializedAcrossFiles_DeclaresUnknownStaticInitialization()
    {
        var sources = new Dictionary<string, string>
        {
            ["Reader.cs"] = """
                public partial class Holder
                {
                    public static int Read()
                    {
                        return Count;
                    }
                }
                """,
            ["Holder.cs"] = """
                public partial class Holder
                {
                    public static int Count = System.Environment.ProcessorCount;
                }
                """
        };
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(path => new ConversionReference(path, [])).ToArray();
        var directory = Path.Combine(Path.GetTempPath(), "calor-1647-partial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var outputs = new List<FileInfo>();
            foreach (var (name, source) in sources)
            {
                var options = new ConversionOptions
                {
                    ModuleName = Path.GetFileNameWithoutExtension(name),
                    References = references,
                    ReferencesAreComplete = true,
                    // Project migration validates the generated C# of all files together.
                    ValidateRoundTripCSharp = false,
                    AdditionalSemanticSyntaxTrees = sources.Where(other => other.Key != name)
                        .Select(other => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(other.Value,
                            new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(
                                Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview), other.Key))
                        .ToArray()
                };
                var result = new CSharpToCalorConverter(options).Convert(source, name);
                Assert.True(result.Success, string.Join("\n", result.Issues));
                var calor = result.CalorSource!.Replace("\r\n", "\n");
                Assert.True(calor.Contains("class Holder partial\n    ! unknown", StringComparison.Ordinal),
                    calor + "\n" + string.Join("\n", result.Issues.Select(issue => issue.Message)));
                var path = Path.Combine(directory, Path.ChangeExtension(name, ".calr"));
                File.WriteAllText(path, calor);
                outputs.Add(new FileInfo(path));
            }

            var sink = new DiagnosticBag();
            var build = CompilationDriver.CompileAll(outputs,
                _ => new CompilationOptions { StatusWriter = TextWriter.Null },
                crossModuleEnforcement: true,
                crossModulePolicy: UnknownCallPolicy.Strict,
                diagnosticSink: sink);
            Assert.False(build.AnyErrors, string.Join("\n", build.Compiled
                .SelectMany(file => file.Result.Diagnostics.Errors).Concat(sink.Errors)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
