using System.Reflection;
using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Migration;
using Calor.Compiler.Parsing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

public sealed class NativeRecordTests
{
    [Theory]
    [InlineData("record P (int:X)", TokenKind.Record)]
    [InlineData("record()", TokenKind.Record)]
    [InlineData("record ()", TokenKind.Record)]
    [InlineData("record.X()", TokenKind.Identifier)]
    [InlineData("@record()", TokenKind.Identifier)]
    [InlineData("@record ()", TokenKind.Identifier)]
    public void RecordKeyword_IsContextualToDeclarationHeaders(string source, TokenKind expected)
    {
        var diagnostics = new DiagnosticBag();
        var tokens = new Lexer(source, diagnostics).TokenizeAllForParser();
        Assert.Equal(expected, tokens[0].Kind);
        Assert.False(diagnostics.HasErrors);
    }

    [Fact]
    public void CallableNamedRecord_RemainsAnOrdinaryCallableAtLineStart()
    {
        var result = Compile("""
            module Records Records
              func @record () → int
                !
                return 7
              func Invoke () → void
                !
                @record()
            """);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        var assembly = Emit(result.GeneratedCode);
        Assert.Equal(7, assembly.GetType("Records.RecordsModule")!.GetMethod("record")!.Invoke(null, null));
        Assert.Null(assembly.GetType("Records.RecordsModule")!.GetMethod("Invoke")!.Invoke(null, null));
    }

    private static ConversionResult Convert(string source)
    {
        var result = new CSharpToCalorConverter().Convert(source, "records.cs");
        Assert.True(result.Success, string.Join("\n", result.Issues.Select(issue => issue.Message)));
        return result;
    }

    private static CompilationResult Compile(string source)
    {
        var result = Program.Compile(source, "records.calr.txt",
            new CompilationOptions { EnableTypeChecking = true, EnforceEffects = true, StatusWriter = TextWriter.Null });
        Assert.DoesNotContain(result.Diagnostics.Errors, diagnostic =>
            diagnostic.Code is "Calor0003" or "Calor0006" or "Calor0007" or DiagnosticCode.UnexpectedToken);
        return result;
    }

    private static Assembly Emit(string source)
    {
        var compilation = CSharpCompilation.Create("Records_" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(GeneratedCSharpCompiler.GlobalUsingsPreamble + source)],
            GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return Assembly.Load(stream.ToArray());
    }

    [Fact]
    public void BareRecord_IsPublicNativeAstWithActualPositionalDeclarations()
    {
        var result = Compile("""
            module Records Records
              record P (int:X, int:Y = 2)
            """);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.Contains("public record P(int X, int Y = 2)", result.GeneratedCode);
        var bag = new DiagnosticBag();
        var module = new Parser(new Lexer("""
            module Records Records
              record P (int:X, int:Y = 2)
            """, bag).TokenizeAllForParser(), bag).Parse();
        Assert.False(bag.HasErrors, string.Join("\n", bag));
        var record = Assert.Single(module.Classes);
        Assert.True(record.IsRecord);
        Assert.False(record.IsStruct);
        Assert.False(record.IsSealed);
        Assert.Equal(2, record.RecordParameters!.Count);
        Assert.Contains(record.RecordPrimaryConstructor, record.Constructors);
        Assert.Contains(record.RecordCopyConstructor, record.Constructors);
        Assert.All(record.RecordPositionalProperties, property =>
        {
            Assert.Equal(Visibility.Public, property.Visibility);
            Assert.NotNull(property.Getter);
            Assert.NotNull(property.Initer);
            Assert.Null(property.Setter);
        });
        Assert.Equal(2, record.RecordPositionalProperties.Count);
        var bound = new Calor.Compiler.Binding.Binder(bag).Bind(module);
        Assert.False(bag.HasErrors, string.Join("\n", bag));
        var symbol = Assert.Single(bound.SymbolsById.Values.OfType<Calor.Compiler.Binding.TypeSymbol>()
            .Where(type => type.Name == "P"));
        Assert.True(symbol.IsRecord);
        Assert.True(symbol.IsReferenceType);
    }

    [Theory]
    [InlineData("Level3_Types/044_Record.cs", 1)]
    [InlineData("Level5_Advanced/100_RecordWithMethods.cs", 2)]
    [InlineData("Level3_Types/103_RecordStruct.cs", 2)]
    public void OriginalScorecardInputs_AreNativeAndReparseWithEffects(string path, int records)
    {
        var root = FindRoot();
        var source = File.ReadAllText(Path.Combine(root, "tests/TestData/CSharpImport", path));
        var conversion = Convert(source);
        Assert.Empty(conversion.Losses);
        RawFrameAssertions.AssertFramed(conversion.CalorSource, present: false);
        Assert.DoesNotContain("§CS{", conversion.CalorSource);
        Assert.Equal(records, conversion.Ast!.Classes.Count(node => node.IsRecord));
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, conversion.CalorSource + "\n" + string.Join("\n", result.Diagnostics));
        Emit(source);
        Emit(result.GeneratedCode);
    }

    [Fact]
    public void NestedRecordStruct_MatchesIndependentGenericOwnerOracle()
    {
        var source = File.ReadAllText(Path.Combine(FindRoot(),
            "tests/TestData/CSharpImport/Level3_Types/104_NestedRecord.cs"));
        var conversion = Convert(source);
        Assert.Empty(conversion.Losses);
        RawFrameAssertions.AssertFramed(conversion.CalorSource, present: false);
        var inner = Assert.Single(Assert.Single(conversion.Ast!.Classes).NestedClasses);
        Assert.True(inner.IsRecord && inner.IsStruct);
        Assert.Equal(Visibility.Private, inner.Visibility);
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, conversion.CalorSource + "\n" + string.Join("\n", result.Diagnostics));

        static (object? Scale, string? Text, bool Equal) Probe(Assembly assembly)
        {
            var owner = assembly.GetType("RecordValues.PrecisionScaleValidator`1")!;
            var nested = owner.GetNestedType("Info", BindingFlags.NonPublic)!.MakeGenericType(typeof(string));
            Assert.True(nested.IsNestedPrivate && nested.IsValueType);
            var info = Activator.CreateInstance(nested, 2, 7)!;
            var validator = Activator.CreateInstance(owner.MakeGenericType(typeof(string)))!;
            return (validator.GetType().GetMethod("GetScale")!.Invoke(validator, [7]),
                info.ToString(), info.Equals(Activator.CreateInstance(nested, 2, 7)));
        }
        Assert.Equal(Probe(Emit(source)), Probe(Emit(result.GeneratedCode)));
    }

    [Fact]
    public void NestedRecord_UsesOuterTypeParameterAndEnforcesMethodRow()
    {
        const string source = """
            public class Outer<T> {
                record Inner(T Value) {
                    public void Log() { System.Console.WriteLine(1); }
                }
            }
            """;
        var conversion = Convert(source);
        Assert.Empty(conversion.Losses);
        var text = conversion.CalorSource!;
        var result = Compile(text);
        Assert.False(result.HasErrors, text + "\n" + string.Join("\n", result.Diagnostics));
        var inner = Emit(result.GeneratedCode).GetType("Outer`1+Inner")!.MakeGenericType(typeof(string));
        Assert.True(inner.IsNestedPrivate);
        Assert.Equal(typeof(string), inner.GetProperty("Value")!.PropertyType);
        Assert.Contains("! cw", text);
        Assert.Contains(Compile(text.Replace("! cw", "!")).Diagnostics.Errors,
            diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect);
    }

    [Theory]
    [InlineData("partial record Inner(int Value);", "record-partial")]
    [InlineData("record Inner([property: System.Obsolete] int Value);", "record-positional-parameter-metadata")]
    [InlineData("record Inner {\n#if FEATURE\npublic int Value;\n#endif\n}", "record-conditional-members")]
    [InlineData("record Inner { public event System.Action Changed; }", "record-member-EventFieldDeclaration")]
    public void UnsupportedNestedRecord_PreservesOnlyMember(string declaration, string reason)
    {
        var conversion = Convert($"public class Outer {{ {declaration} public int Count() => 1; }}");
        var outer = Assert.Single(conversion.Ast!.Classes);
        Assert.Empty(outer.NestedClasses);
        Assert.Equal(declaration, Assert.Single(outer.InteropBlocks).CSharpCode.Trim());
        Assert.Equal(reason, Assert.Single(conversion.Losses).Feature);
        Assert.Equal("Count", Assert.Single(outer.Methods).Name);
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Emit(result.GeneratedCode);
    }

    [Fact]
    public void NestedRecord_ExplicitHidingIsNotDiscarded()
    {
        const string source = """
            public class Base { public record Inner(int Value); }
            public class Derived : Base { public new record Inner(string Value); }
            """;
        var conversion = Convert(source);
        Assert.Equal("record-nested-declaration", Assert.Single(conversion.Losses).Feature);
        var derived = conversion.Ast!.Classes.Single(node => node.Name == "Derived");
        Assert.Equal("public new record Inner(string Value);", Assert.Single(derived.InteropBlocks).CSharpCode.Trim());
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Emit(result.GeneratedCode);
    }

    [Fact]
    public void PositionalRecord_ClrIdentityEqualityCloneDeconstructionAndDefaultsMatchIndependentOracle()
    {
        const string declarations = "namespace Records { public record P(int X, int Y = 2); }";
        const string probe = """
            namespace Records {
              public static class Probe {
                public static string Run() {
                  var a = new P(1);
                  var b = a with { X = 3 };
                  var (x, y) = b;
                  return $"{a == new P(1, 2)}|{a.GetHashCode() == new P(1, 2).GetHashCode()}|{a}|{b}|{x}|{y}|{a.X}";
                }
              }
            }
            """;
        var conversion = Convert(declarations);
        Assert.Empty(conversion.Losses);
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, conversion.CalorSource + "\n" + string.Join("\n", result.Diagnostics));
        var original = Emit(declarations + probe);
        var generated = Emit(result.GeneratedCode + probe);
        Assert.Equal(original.GetType("Records.Probe")!.GetMethod("Run")!.Invoke(null, null),
            generated.GetType("Records.Probe")!.GetMethod("Run")!.Invoke(null, null));
        var record = generated.GetType("Records.P")!;
        Assert.False(record.IsValueType);
        Assert.False(record.IsSealed);
        Assert.NotNull(record.GetMethod("<Clone>$"));
        Assert.NotNull(record.GetProperty("EqualityContract", BindingFlags.Instance | BindingFlags.NonPublic));
        Assert.Contains(typeof(System.Runtime.CompilerServices.IsExternalInit),
            record.GetProperty("X")!.SetMethod!.ReturnParameter.GetRequiredCustomModifiers());
        Assert.Equal(2, record.GetMethod("Deconstruct")!.GetParameters().Length);
        Assert.Equal(2, record.GetConstructors().Single().GetParameters()[1].DefaultValue);
        var a = Activator.CreateInstance(record, 1, 2)!;
        var b = Activator.CreateInstance(record, 1, 2)!;
        var wrong = Activator.CreateInstance(record, 1, 3)!;
        Assert.True(a.Equals(b));
        Assert.False(a.Equals(wrong));
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotSame(a, record.GetMethod("<Clone>$")!.Invoke(a, null));
    }

    [Fact]
    public void DerivedRecords_RetainBaseStateEqualityContractAndPolymorphicClone()
    {
        const string declarations = """
            namespace Records {
              public record IBase(int X);
              public sealed record Derived(int X, string Label) : IBase(X);
            }
            """;
        const string probe = """
            namespace Records {
              public static class Probe {
                public static string Run() {
                  IBase a = new Derived(4, "a");
                  var copy = a with { X = 9 };
                  return $"{a == new IBase(4)}|{a == new Derived(4, "a")}|{a == new Derived(4, "b")}|{copy.GetType().Name}|{copy.X}|{((Derived)copy).Label}|{a.X}";
                }
              }
            }
            """;
        var conversion = Convert(declarations);
        Assert.Empty(conversion.Losses);
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, conversion.CalorSource + "\n" + string.Join("\n", result.Diagnostics));
        Assert.Equal(Emit(declarations + probe).GetType("Records.Probe")!.GetMethod("Run")!.Invoke(null, null),
            Emit(result.GeneratedCode + probe).GetType("Records.Probe")!.GetMethod("Run")!.Invoke(null, null));
        var authored = Compile("""
            module Records Records block
              record IBase (int:X)
              record Derived sealed (int:X, string:Label)
                extends IBase(X)
            """);
        Assert.False(authored.HasErrors, string.Join("\n", authored.Diagnostics));
        Assert.Equal(Emit(declarations + probe).GetType("Records.Probe")!.GetMethod("Run")!.Invoke(null, null),
            Emit(authored.GeneratedCode + probe).GetType("Records.Probe")!.GetMethod("Run")!.Invoke(null, null));
    }

    [Fact]
    public void DerivedPositionalRecord_CannotHideForbiddenInheritedInitEffect()
    {
        const string source = """
            module DerivedInit DerivedInit
              record Base (int:X)
                property int:X
                  get
                    return 0
                  init
                    Console.WriteLine("base init")
              record Derived (int:X)
                extends Base(X)
              func Copy (Derived:value) → Derived
                ! alloc,mut
                return value with { X = 1 }
            """;
        var refused = Compile(source);
        Assert.Contains(refused.Diagnostics.Errors, error => error.Code == "Calor0423"
            && error.Message.Contains("Base.X", StringComparison.Ordinal));
        var declared = Compile(source.Replace("! alloc,mut", "! alloc,mut,cw", StringComparison.Ordinal));
        Assert.Contains(declared.Diagnostics.Errors, error => error.Code == "Calor0423"
            && error.Message.Contains("Base.X", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("()", "()", 0)]
    [InlineData("(int:X)", "(3)", 1)]
    [InlineData("(int:X, int:Y)", "(3, 7)", 2)]
    public void IndentedRecordExtends_PreservesEmptyAndMultipleBaseArguments(
        string parameters, string arguments, int count)
    {
        var result = Compile($$"""
            module Records Records block
              record Base {{parameters}}
              record Derived ()
                extends Base{{arguments}}
            """);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        var derived = Assert.Single(result.Ast!.Classes.Where(record => record.Name == "Derived"));
        Assert.NotNull(derived.RecordBaseArguments);
        Assert.Equal(count, derived.RecordBaseArguments.Count);
        var type = Emit(result.GeneratedCode).GetType("Records.Derived")!;
        var value = Activator.CreateInstance(type);
        Assert.NotNull(value);
        if (count > 0)
            Assert.Equal(3, type.GetProperty("X")!.GetValue(value));
        if (count > 1)
            Assert.Equal(7, type.GetProperty("Y")!.GetValue(value));
    }

    [Fact]
    public void RecordOperatorsAndConversions_ExecuteWithoutChangingValueSemantics()
    {
        const string declarations = """
            namespace Records {
              public record Money(decimal Amount, string Currency) {
                public static Money operator +(Money a, Money b) =>
                  new Money(a.Amount + b.Amount, a.Currency);
              }
              public record Celsius(double Value) {
                public static implicit operator double(Celsius c) => c.Value;
              }
            }
            """;
        const string probe = """
            namespace Records {
              public static class Probe {
                public static bool Run() {
                  var a = new Money(2m, "USD");
                  var b = new Money(3m, "USD");
                  return a + b == new Money(5m, "USD")
                    && (double)new Celsius(3) == 3
                    && new Celsius(3) == new Celsius(3);
                }
              }
            }
            """;
        var conversion = Convert(declarations);
        Assert.Empty(conversion.Losses);
        Assert.All(conversion.Ast!.Classes, record =>
        {
            Assert.True(record.IsRecord);
            Assert.Single(record.OperatorOverloads);
        });
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.Equal(true, Emit(declarations + probe).GetType("Records.Probe")!.GetMethod("Run")!.Invoke(null, null));
        Assert.Equal(true, Emit(result.GeneratedCode + probe).GetType("Records.Probe")!.GetMethod("Run")!.Invoke(null, null));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RecordStructs_MatchIndependentClrOracle(bool positional, bool readOnly)
    {
        var modifier = readOnly ? "readonly " : "";
        var accessor = readOnly ? "init" : "set";
        var body = positional ? "(int X, int Y = 2);"
            : $" {{ public int X {{ get; {accessor}; }} public int Y {{ get; {accessor}; }} }}";
        var declarations = $"namespace Records {{ public {modifier}record struct P{body} }}";
        var conversion = Convert(declarations);
        Assert.Empty(conversion.Losses);
        RawFrameAssertions.AssertFramed(conversion.CalorSource, present: false);
        Assert.Contains("record P struct" + (readOnly ? " readonly" : ""), conversion.CalorSource);
        var record = Assert.Single(conversion.Ast!.Classes);
        Assert.True(record.IsRecord && record.IsStruct);
        Assert.Equal(readOnly, record.IsReadOnly);
        Assert.Null(record.RecordCopyConstructor);
        Assert.Equal(positional ? 2 : 0, record.RecordPositionalProperties.Count);
        Assert.All(record.Properties, property =>
        {
            Assert.Equal(readOnly, property.Initer != null);
            Assert.Equal(!readOnly, property.Setter != null);
        });
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, conversion.CalorSource + "\n" + string.Join("\n", result.Diagnostics));
        var probe = $$"""
            namespace Records {
              public static class Probe {
                public static string Run() {
                  var a = {{(positional ? "new P(1)" : "new P { X = 1, Y = 2 }")}};
                  var b = a with { X = 3 };
                  {{(positional ? "var (x, y) = b;" : "var (x, y) = (b.X, b.Y);")}}
                  var copy = a;
                  {{(readOnly ? "" : "copy.X = 5;")}}
                  var equal = new P { X = 1, Y = 2 };
                  return $"{a == equal}|{a != b}|{a.GetHashCode()}|{a}|{b}|{x}|{y}|{default(P)}|{copy}|{a.X}";
                }
              }
            }
            """;
        var original = Emit(declarations + probe);
        var generated = Emit(result.GeneratedCode + probe);
        Assert.Equal(original.GetType("Records.Probe")!.GetMethod("Run")!.Invoke(null, null),
            generated.GetType("Records.Probe")!.GetMethod("Run")!.Invoke(null, null));
        var type = generated.GetType("Records.P")!;
        Assert.True(type.IsValueType);
        Assert.Equal(readOnly, type.IsDefined(typeof(System.Runtime.CompilerServices.IsReadOnlyAttribute)));
        Assert.Equal(readOnly, type.GetProperty("X")!.SetMethod!.ReturnParameter.GetRequiredCustomModifiers()
            .Contains(typeof(System.Runtime.CompilerServices.IsExternalInit)));
        Assert.Equal(positional, type.GetMethod("Deconstruct") != null);
        Assert.Null(type.GetMethod("<Clone>$"));
    }

    [Fact]
    public void RecordStructWith_CopiesWithoutCallingAConstructorOrAllocating()
    {
        const string source = """
            module Records Records
              record P struct (int:X)
              func Copy public (P:p) → P
                ! mut
                return p with { X = 2 }
            """;
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        new EffectEnforcementPass(diagnostics, policy: UnknownCallPolicy.Strict).Enforce(module);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        var result = Compile(source);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Emit(result.GeneratedCode);
    }

    [Theory]
    [InlineData("public record P([property: System.Obsolete] int X);", "record-positional-parameter-metadata")]
    [InlineData("public record P { public event System.Action? Changed; }", "record-member-EventFieldDeclaration")]
    [InlineData("public partial record P(int X);", "record-partial")]
    public void UnsupportedVariants_PreserveExactCSharpWithExplicitReason(string source, string reason)
    {
        var conversion = Convert(source);
        var interop = Assert.Single(conversion.Ast!.InteropBlocks);
        Assert.Equal(source, interop.CSharpCode.Trim());
        Assert.Equal(reason, Assert.Single(conversion.Losses).Feature);
        Assert.Empty(conversion.Ast.Classes);
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Emit(result.GeneratedCode);
    }

    [Fact]
    public void WrongConstructorSignature_IsNotSilentlyAccepted()
    {
        var wrongSignature = Compile("""
            module Records Records
              record P (int:X)
              func Make () → P
                ! alloc
                return new P("wrong")
            """);
        Assert.True(wrongSignature.HasErrors);
        Assert.NotEmpty(wrongSignature.Diagnostics.Errors);
    }

    [Theory]
    [InlineData("readonly (int:X)")]
    [InlineData("struct sealed")]
    [InlineData("struct (int:X) : B(X)")]
    [InlineData("struct\n    extends B")]
    public void InvalidRecordHeaders_AreRejected(string header)
    {
        var wrongKind = Compile($"module Records Records\n  record P {header}");
        Assert.True(wrongKind.HasErrors);
        Assert.Contains(wrongKind.Diagnostics.Errors, error => error.Code == DiagnosticCode.InvalidModifier);
    }

    [Theory]
    [InlineData("pub")]
    [InlineData("priv")]
    public void ConstructorEffects_ChargeActualConstructorAndCaller(string visibility)
    {
        var result = Compile($$"""
            module Records Records
              record P
                ctor (int:x)
                  Console.WriteLine("ctor")
              func Make {{(visibility == "pub" ? "public" : "private")}} () → P
                {{(visibility == "pub" ? "! alloc\n    " : "")}}return new P(1)
              {{(visibility == "pub" ? "" : "func Use public () → P\n    ! alloc\n    return Make()")}}
            """);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "Calor0422");
    }

    [Theory]
    [InlineData("pub")]
    [InlineData("priv")]
    public void PublicAndPrivateRecordConstructors_UseTheSameRealEffectContract(string visibility)
    {
        var result = Compile($$"""
            module Records Records
              record P
                ctor {{(visibility == "pub" ? "public" : "private")}} (int:x)
                  Console.WriteLine("ctor")
                func Make static () → P
                  ! alloc
                  return new P(1)
            """);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "Calor0422");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.UnknownExternalCall);
    }

    [Fact]
    public void CopyAndInitBodies_AreNotLaunderedByWith()
    {
        var result = Compile("""
            module Records Records
              record P (int:X)
                ctor protected (P:original)
                  Console.WriteLine("copy")
                property int:Value
                  get
                    return 0
                  init
                    Console.WriteLine("init")
                func Copy () → P
                  ! alloc,mut
                  return this with { Value = 2 }
            """);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.ForbiddenEffect);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "Calor0422");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "Calor0423");
    }

    [Fact]
    public void UnknownConstructor_StillReportsCalor0411()
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer("""
            module Records Records
              record P (int:X)
              func Make () → P
                ! alloc
                return new P("wrong")
            """, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        new EffectEnforcementPass(diagnostics, policy: UnknownCallPolicy.Strict).Enforce(module);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.UnknownExternalCall);
    }

    [Fact]
    public void OriginalRecordMethodsAndState_MatchIndependentCSharpOracle()
    {
        var source = File.ReadAllText(Path.Combine(FindRoot(),
            "tests/TestData/CSharpImport/Level5_Advanced/100_RecordWithMethods.cs"));
        var conversion = Convert(source);
        Assert.Empty(conversion.Losses);
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        static object[] Observe(Assembly assembly)
        {
            var person = assembly.GetType("RecordWithMethods.Person")!;
            var original = Activator.CreateInstance(person, "Ada", "Lovelace", 17)!;
            var aged = person.GetMethod("WithAge")!.Invoke(original, [18])!;
            var point = assembly.GetType("RecordWithMethods.Point3D")!;
            var a = Activator.CreateInstance(point, 3d, 4d, 0d)!;
            var scaled = point.GetMethod("Scale")!.Invoke(a, [2d])!;
            var sum = point.GetMethod("Add")!.Invoke(a, [scaled])!;
            return [
                person.GetProperty("FullName")!.GetValue(original)!,
                person.GetProperty("IsAdult")!.GetValue(original)!,
                person.GetProperty("IsAdult")!.GetValue(aged)!,
                person.GetProperty("Age")!.GetValue(original)!,
                person.GetMethod("Greet")!.Invoke(aged, null)!,
                point.GetProperty("Magnitude")!.GetValue(a)!,
                point.GetProperty("X")!.GetValue(sum)!,
                point.GetProperty("Y")!.GetValue(sum)!,
                point.GetProperty("Z")!.GetValue(point.GetProperty("Origin")!.GetValue(null))!
            ];
        }
        Assert.Equal(Observe(Emit(source)), Observe(Emit(result.GeneratedCode)));
    }

    [Theory]
    [InlineData("public record P<T>(T Value);")]
    [InlineData("public record P { public int Value { get; init; } = 7; }")]
    public void AdditionalRecordShapes_PreserveNativeAstAndClrKind(string declaration)
    {
        var conversion = Convert(declaration);
        Assert.Empty(conversion.Losses);
        Assert.All(conversion.Ast!.Classes, record => Assert.True(record.IsRecord));
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, conversion.CalorSource + "\n" + string.Join("\n", result.Diagnostics));
        Assert.Contains(Emit(result.GeneratedCode).GetTypes(), type => type.GetMethod("<Clone>$") != null);
    }

    [Fact]
    public void CustomCopyConstructor_PreservesStateAndImplicitDefaultConstructor()
    {
        const string source = """
            namespace Records {
              public record P {
                public int Value { get; init; } = 7;
                protected P(P other) { Value = other.Value + 1; }
                public static P Make() => new P();
                public P Copy() => this with { };
              }
            }
            """;
        var conversion = Convert(source);
        Assert.Empty(conversion.Losses);
        var result = Compile(conversion.CalorSource!);
        Assert.False(result.HasErrors, conversion.CalorSource + "\n" + string.Join("\n", result.Diagnostics));
        static (int Original, int Copy) Observe(Assembly assembly)
        {
            var type = assembly.GetType("Records.P")!;
            var original = type.GetMethod("Make")!.Invoke(null, null)!;
            var copy = type.GetMethod("Copy")!.Invoke(original, null)!;
            Assert.NotSame(original, copy);
            return ((int)type.GetProperty("Value")!.GetValue(original)!,
                (int)type.GetProperty("Value")!.GetValue(copy)!);
        }
        Assert.Equal((7, 8), Observe(Emit(source)));
        Assert.Equal(Observe(Emit(source)), Observe(Emit(result.GeneratedCode)));
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Directory.Build.props")))
                return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
