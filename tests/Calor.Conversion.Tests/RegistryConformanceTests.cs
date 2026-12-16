using Calor.Compiler.Ast;
using Calor.Compiler.Migration;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace Calor.Conversion.Tests;

/// <summary>
/// W1 Slice 3 (#773/#774/#770): conformance tests binding FeatureSupport
/// registry claims to actual converter behavior, and regression tests proving
/// unsupported constructs escalate to §CSHARP interop preservation instead of
/// silently substituting semantics (char→string, unknown-op→Add, pattern
/// broadening, compound-assignment operator drops).
/// </summary>
public class RegistryConformanceTests
{
    private readonly ITestOutputHelper _output;

    public RegistryConformanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static ConversionResult Convert(
        string csharp,
        bool selectActiveBranchLossy = false,
        IEnumerable<string>? symbols = null,
        bool preserveDocumentationComments = true)
    {
        var converter = new CSharpToCalorConverter(new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy,
            ModuleName = "ConformanceTest",
            GracefulFallback = true,
            AutoGenerateIds = true,
            PreserveDocumentationComments = preserveDocumentationComments,
            ParseOptions = new CSharpParseOptions(
                preprocessorSymbols: symbols),
            PreprocessorMode = selectActiveBranchLossy
                ? PreprocessorConversionMode.SelectActiveBranchLossy
                : PreprocessorConversionMode.PreserveAllBranches
        });
        return converter.Convert(csharp, "Conformance.cs");
    }

    /// <summary>Full round trip: C# → Calor → parse → emitted C# (must all succeed).</summary>
    private RoundTripResult RoundTrip(string csharp)
    {
        var result = TestHelpers.FullRoundTrip(csharp, "ConformanceTest");
        Assert.True(result.ConversionSuccess,
            "Conversion failed: " + string.Join("; ", result.ConversionIssues));
        Assert.True(result.CalorParseSuccess,
            $"Emitted Calor does not parse:\n{result.CalorSource}");
        return result;
    }

    // ------------------------------------------------------------------
    // Record classes retain native identity; unsupported variants remain exact C#.
    // ------------------------------------------------------------------

    [Fact]
    public void Registry_RecordClasses_AreNative()
    {
        Assert.Equal(SupportLevel.Full, FeatureSupport.GetSupportLevel("record"));
    }

    [Fact]
    public void Record_IsNative_NotBrokenOrdinaryClass()
    {
        var csharp = """
            public record Person(string Name, int Age);
            """;

        var result = Convert(csharp);

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.NotNull(result.CalorSource);
        _output.WriteLine(result.CalorSource);

        TestHelpers.AssertRawFraming(result.CalorSource, present: false);
        Assert.Contains("record Person (string:Name, int:Age)", result.CalorSource);
        Assert.DoesNotContain("class Person", result.CalorSource);
        var record = Assert.Single(result.Ast!.Classes);
        Assert.True(record.IsRecord);
        Assert.Equal(Visibility.Public, record.Visibility);
        Assert.Empty(result.Losses);
    }

    [Fact]
    public void Record_RoundTrip_EmitsCompilableRecord()
    {
        var result = RoundTrip("""
            public record Person(string Name, int Age);
            """);

        // The emitted C# carries the original record and compiles.
        Assert.Contains("record Person", result.EmittedCSharp);
        Assert.True(result.RoslynSuccess,
            "Round-tripped record does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Theory]
    [InlineData(
        "public readonly record struct Point<T>(T X, T Y) where T : unmanaged;",
        "readonly record struct Point<T>",
        0)]
    [InlineData(
        "[System.Obsolete] public record Base(int X); public record Derived(int X, int Y) : Base(X);",
        "record Derived(int X, int Y) : Base(X)",
        0)]
    [InlineData(
        "public partial record Person(string Name); public partial record Person { public void Deconstruct(out string name) => name = Name; }",
        "partial record Person",
        2)]
    [InlineData(
        "public record Nominal { public int Value { get; init; } protected Nominal(Nominal other) { Value = other.Value; } }",
        "protected Nominal(Nominal other)",
        0)]
    public void RecordVariants_PreserveKindAndCompile(
        string csharp,
        string expectedText,
        int expectedLossCount)
    {
        var conversion = Convert(csharp);
        var result = RoundTrip(csharp);

        Assert.Contains(expectedText, result.EmittedCSharp);
        Assert.True(
            result.RoslynSuccess,
            "Round-tripped record variant does not compile: "
            + string.Join("; ", result.RoslynErrors));
        var recordLosses = conversion.Losses
            .Where(loss => loss.Feature.StartsWith("record", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(expectedLossCount, recordLosses.Count);
        Assert.All(
            recordLosses,
            loss => Assert.Equal(
                ConversionLossKind.InteropPreserved,
                loss.Kind));
    }

    [Fact]
    public void RecordNestedInInterface_IsPreserved()
    {
        const string csharp = "public interface IContainer { public record Inner(int Value); }";
        var conversion = Convert(csharp);
        var result = RoundTrip(csharp);

        var loss = Assert.Single(conversion.Losses.Where(item =>
            item.Feature == "record-nested-declaration"));
        Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
        Assert.DoesNotContain(
            conversion.Losses,
            item => item.Kind == ConversionLossKind.Dropped);
        Assert.Contains("record Inner(int Value)", result.EmittedCSharp);
        Assert.True(
            result.RoslynSuccess,
            "Round-tripped nested record does not compile: "
            + string.Join("; ", result.RoslynErrors));
    }

    [Theory]
    [InlineData("public class Container")]
    [InlineData("public struct Container")]
    [InlineData("public interface Container")]
    public void ActiveConditionalNestedRecord_IsAttributedAndNeverDropped(
        string container)
    {
        var csharp = $$"""
            {{container}}
            {
            #if FEATURE
                public record Inner(int Value);
            #endif
            }
            """;

        var conversion = Convert(
            csharp,
            symbols: ["FEATURE"]);
        var result = RoundTrip(csharp);

        var recordLoss = Assert.Single(conversion.Losses.Where(item =>
            item.Feature == "record-nested-declaration"));
        Assert.Equal(
            ConversionLossKind.InteropPreserved,
            recordLoss.Kind);
        Assert.DoesNotContain(
            conversion.Losses,
            item => item.Kind == ConversionLossKind.Dropped);
        Assert.Contains("#if FEATURE", result.EmittedCSharp);
        Assert.Contains("record Inner(int Value)", result.EmittedCSharp);
        Assert.True(result.RoslynSuccess);
    }

    [Theory]
    [InlineData("class")]
    [InlineData("struct")]
    public void NestedRecord_IsNativeAlongsideOtherMembers(string container)
    {
        var csharp = $$"""
            public {{container}} Container
            {
                public record Inner(int Value);
                public int Count() { return 1; }
            }
            """;

        var result = Convert(csharp);

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.Empty(result.Losses);
        var owner = Assert.Single(result.Ast!.Classes);
        var inner = Assert.Single(owner.NestedClasses);
        Assert.True(inner.IsRecord);
        Assert.Equal(Visibility.Public, inner.Visibility);
        Assert.Contains("func Count ()", result.CalorSource);
        Assert.Equal("Count", Assert.Single(owner.Methods).Name);
        var roundTrip = RoundTrip(csharp);
        Assert.Contains("public record Inner(int Value)", roundTrip.EmittedCSharp);
        Assert.True(roundTrip.RoslynSuccess, string.Join("; ", roundTrip.RoslynErrors));
    }

    // ------------------------------------------------------------------
    // Preprocessor directives (#772/#773): preservation is the default; explicit
    // Roslyn-selected lossy mode records every removed conditional directive.
    // ------------------------------------------------------------------

    [Fact]
    public void Registry_PreprocessorDirective_IsNotClaimedFull()
    {
        Assert.NotEqual(SupportLevel.Full, FeatureSupport.GetSupportLevel("preprocessor-directive"));
        Assert.Equal(
            SupportLevel.Partial,
            FeatureSupport.GetSupportLevel("conditional-declaration"));
        Assert.Equal(
            SupportLevel.NotSupported,
            FeatureSupport.GetSupportLevel("conditional-member"));
        Assert.Equal(
            SupportLevel.NotSupported,
            FeatureSupport.GetSupportLevel("conditional-statement"));
        Assert.Equal(
            SupportLevel.Partial,
            FeatureSupport.GetSupportLevel("conditional-unmodeled-placement"));
        Assert.Equal(
            SupportLevel.NotSupported,
            FeatureSupport.GetSupportLevel("conditional-namespace"));
        Assert.Equal(SupportLevel.Partial, FeatureSupport.GetSupportLevel("pragma"));
        Assert.Equal(
            SupportLevel.NotSupported,
            FeatureSupport.GetSupportLevel("nullable-directive"));
    }

    [Fact]
    public void SelectedBranchLossy_RecordsLossPerConditionalDirective()
    {
        var csharp = """
            public class Config
            {
            #if DEBUG
                public int Mode() { return 1; }
            #else
                public int Mode() { return 2; }
            #endif
            }
            """;

        var result = Convert(csharp, selectActiveBranchLossy: true);

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));

        var ppLosses = result.Context.Losses
            .Where(l => l.Kind == ConversionLossKind.PreprocessorStripped)
            .ToList();
        foreach (var loss in ppLosses) _output.WriteLine(loss.ToString());

        Assert.Equal(3, ppLosses.Count);
        Assert.Contains(ppLosses, l => l.Description.Contains("#if DEBUG") && l.Line == 3);
        Assert.Contains(ppLosses, l => l.Description.Contains("#else") && l.Line == 5);
        Assert.Contains(ppLosses, l => l.Description.Contains("#endif") && l.Line == 7);
    }

    [Fact]
    public void SelectedBranchLossy_RegionDirectives_NotCountedAsLoss()
    {
        var csharp = """
            public class Config
            {
            #region Fields
                private int _x;
            #endregion
            }
            """;

        var result = Convert(csharp, selectActiveBranchLossy: true);

        Assert.True(result.Success);
        Assert.DoesNotContain(result.Context.Losses,
            l => l.Kind == ConversionLossKind.PreprocessorStripped);
    }

    // ------------------------------------------------------------------
    // Char literals (#774, #1335): native character representation, never a
    // silent string literal.
    // ------------------------------------------------------------------

    [Fact]
    public void Registry_CharLiteral_IsFull()
    {
        Assert.Equal(SupportLevel.Full, FeatureSupport.GetSupportLevel("char-literal"));
    }

    [Fact]
    public void CharLiteral_ConvertsToNativeCharacterLiteral()
    {
        var result = RoundTrip("""
            public class Chars
            {
                public bool IsSlash(char c)
                {
                    return c == '/';
                }
            }
            """);

        _output.WriteLine(result.CalorSource!);
        Assert.Contains("'/'", result.CalorSource);

        // Emitted C# has a real char literal — char semantics preserved.
        _output.WriteLine(result.EmittedCSharp!);
        Assert.Contains("'/'", result.EmittedCSharp);
        Assert.DoesNotContain("c == \"/\"", result.EmittedCSharp);
        Assert.True(result.RoslynSuccess,
            "Char round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void CharLiteral_EscapedChar_RoundTrips()
    {
        var result = RoundTrip("""
            public class Chars
            {
                public bool IsNewline(char c)
                {
                    return c == '\n';
                }
            }
            """);

        _output.WriteLine(result.EmittedCSharp!);
        Assert.Contains("'\\n'", result.EmittedCSharp);
        Assert.True(result.RoslynSuccess,
            "Escaped char round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    // ------------------------------------------------------------------
    // Unknown operators (#774): never substituted — the containing member is
    // preserved as §CSHARP interop with the ORIGINAL semantics.
    // ------------------------------------------------------------------

    [Fact]
    public void UnsignedRightShift_EscalatesToMemberInterop()
    {
        var csharp = """
            public class Shifter
            {
                public int Shift(int x)
                {
                    return x >>> 2;
                }
                public int Untouched() { return 1; }
            }
            """;

        var result = Convert(csharp);

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        _output.WriteLine(result.CalorSource!);

        // The member with >>> is preserved verbatim — original operator intact.
        TestHelpers.AssertRawFraming(result.CalorSource);
        Assert.Contains(">>> 2", result.CalorSource);
        // The unsupported operator must NOT be silently converted to addition.
        Assert.DoesNotContain("(x + 2)", result.CalorSource);
        // Sibling members still convert natively.
        Assert.Contains("Untouched", result.CalorSource);
        Assert.Contains("func Untouched ()", result.CalorSource);
        Assert.Equal("Untouched", Assert.Single(Assert.Single(result.Ast!.Classes).Methods).Name);

        Assert.Contains(result.Context.Losses,
            l => l.Kind == ConversionLossKind.InteropPreserved);
    }

    [Fact]
    public void UnsignedRightShiftAssignment_EscalatesToMemberInterop()
    {
        var csharp = """
            public class Shifter
            {
                public int Shift(int x)
                {
                    x >>>= 1;
                    return x;
                }
            }
            """;

        var result = Convert(csharp);

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        _output.WriteLine(result.CalorSource!);

        TestHelpers.AssertRawFraming(result.CalorSource);
        Assert.Contains(">>>= 1", result.CalorSource);
        // Must not degrade to a plain assignment x = 1.
        Assert.DoesNotContain("§ASSIGN x 1", result.CalorSource);
    }

    [Fact]
    public void CompoundAssignment_BitwiseAndShift_ConvertNatively()
    {
        var result = RoundTrip("""
            public class Bits
            {
                public int Mask(int x)
                {
                    x &= 0xFF;
                    x <<= 2;
                    x |= 1;
                    return x;
                }
            }
            """);

        _output.WriteLine(result.EmittedCSharp!);
        // Operators preserved through the round trip (either compound or expanded form).
        Assert.True(
            result.EmittedCSharp!.Contains("&") && result.EmittedCSharp.Contains("<<") && result.EmittedCSharp.Contains("|"),
            $"Compound assignment operators lost in round trip:\n{result.EmittedCSharp}");
        Assert.True(result.RoslynSuccess,
            "Compound-assignment round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void CompoundAssignment_InExpressionContext_KeepsOperator()
    {
        // Old behavior: `total += x` in expression context hoisted `total = x`,
        // silently dropping the +. The compound operator must survive.
        var result = RoundTrip("""
            public class Acc
            {
                public int Sum(int x)
                {
                    int total = 0;
                    int y = (total += x);
                    return total + y;
                }
            }
            """);

        _output.WriteLine(result.CalorSource!);
        _output.WriteLine(result.EmittedCSharp!);
        // The emitted C# must not contain the operator-dropping form `total = x;`.
        Assert.DoesNotContain("total = x;", result.EmittedCSharp);
        Assert.True(result.RoslynSuccess,
            "Expression-context compound assignment does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    // ------------------------------------------------------------------
    // Prefix unary operators (#774): exhaustive SyntaxKind mapping — an
    // unknown prefix operator must never silently become negation, and unary
    // plus uses a native cast only for proven built-in numeric promotion.
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("-x", "(- x")]     // unary minus  → negate
    [InlineData("!b", "(! b")]     // logical not
    [InlineData("~x", "(~ x")]     // bitwise not
    public void PrefixUnary_KnownOperators_ConvertNatively(string expr, string expectedCalor)
    {
        var isBool = expr.Contains('b');
        var type = isBool ? "bool" : "int";
        var result = RoundTrip($$"""
            public class U
            {
                public {{type}} M({{type}} x, bool b)
                {
                    return {{expr}};
                }
            }
            """);

        _output.WriteLine(result.CalorSource!);
        TestHelpers.AssertRawFraming(result.CalorSource, present: false);
        Assert.Empty(result.SemanticLosses);
        Assert.True(result.CalorSource!.Contains($"({expr})", StringComparison.Ordinal),
            $"Expected the native equivalent of {expectedCalor}:\n{result.CalorSource}");
        Assert.True(result.RoslynSuccess,
            "Prefix-unary round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void PrefixUnary_UserDefinedUnaryPlus_EscalatesToInterop()
    {
        var csharp = """
            public class U
            {
                public static U operator +(U x) { return new U(); }
                public U Pos(U x)
                {
                    return +x;
                }
                public int Untouched() { return 1; }
            }
            """;

        var result = Convert(csharp);

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        _output.WriteLine(result.CalorSource!);

        // Preserved verbatim — the unary + survives, never becomes negation.
        TestHelpers.AssertRawFraming(result.CalorSource);
        Assert.Contains("+x", result.CalorSource);
        Assert.DoesNotContain("(- x)", result.CalorSource);
        // Sibling member still converts natively.
        Assert.Contains("Untouched", result.CalorSource);
        Assert.Contains(result.Context.Losses,
            l => l.Kind == ConversionLossKind.InteropPreserved);
    }

    // ------------------------------------------------------------------
    // Registry no-silent-default proof (#774 requirement 8): every C# binary
    // operator either maps to its OWN Calor operator or escalates — never to a
    // different operator (the old default was addition).
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("+", "int", "(+ a b)")]
    [InlineData("-", "int", "(- a b)")]
    [InlineData("*", "int", "(* a b)")]
    [InlineData("/", "int", "(/ a b)")]
    [InlineData("%", "int", "(% a b)")]
    [InlineData("&", "int", "(& a b)")]
    [InlineData("|", "int", "(| a b)")]
    [InlineData("^", "int", "(^ a b)")]
    [InlineData("<<", "int", "(<< a b)")]
    [InlineData(">>", "int", "(>> a b)")]
    [InlineData("==", "int", "(== a b)")]
    [InlineData("!=", "int", "(!= a b)")]
    [InlineData("<", "int", "(< a b)")]
    [InlineData("<=", "int", "(<= a b)")]
    [InlineData(">", "int", "(> a b)")]
    [InlineData(">=", "int", "(>= a b)")]
    [InlineData("&&", "bool", "(&& a b)")]
    [InlineData("||", "bool", "(|| a b)")]
    public void Registry_BinaryOperator_MapsToOwnOperator_NeverDefaultsToAdd(
        string op, string operandType, string expectedCalor)
    {
        var retType = op is "==" or "!=" or "<" or "<=" or ">" or ">=" or "&&" or "||"
            ? "bool" : operandType;
        var result = Convert($$"""
            public class Ops
            {
                public {{retType}} M({{operandType}} a, {{operandType}} b)
                {
                    return a {{op}} b;
                }
            }
            """);

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        _output.WriteLine(result.CalorSource!);

        TestHelpers.AssertRawFraming(result.CalorSource, present: false);
        Assert.Empty(result.Losses);
        Assert.True(result.CalorSource!.Contains($"(a {op} b)", StringComparison.Ordinal),
            $"Expected the native equivalent of {expectedCalor}:\n{result.CalorSource}");
        // The old silent default turned unknown operators into addition — prove
        // no non-additive operator ever produced an `(a + b)` form.
        if (op != "+")
            Assert.DoesNotContain("(a + b)", result.CalorSource);
    }

    // ------------------------------------------------------------------
    // Numeric literal width / signedness (#774 requirement 7): the suffixes
    // that determine precision / overload resolution / signedness must survive
    // C# → Calor → C# FAITHFULLY (via the SINGLE:/LONG:/UINT:/ULONG: typed
    // literals), never silently narrowed, widened, or re-signed. Values chosen
    // so the suffix — not the magnitude — is the only thing carrying the type.
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("float", "3.14f", "3.14f")]                 // single, NOT widened to double
    [InlineData("long", "5L", "5L")]                        // long that fits an int
    [InlineData("uint", "7u", "7U")]                        // uint that fits an int
    [InlineData("uint", "4000000000u", "4000000000U")]      // uint above int range, NOT a long
    [InlineData("ulong", "18446744073709551615UL", "UL")]   // unsigned 64-bit max
    [InlineData("decimal", "1.5m", "1.5m")]                 // decimal (already worked — regression guard)
    public void NumericLiteral_WidthAndSignedness_SurviveRoundTrip_Faithfully(
        string type, string literal, string expectedInCSharp)
    {
        var result = RoundTrip($$"""
            public class Nums
            {
                public {{type}} M()
                {
                    return {{literal}};
                }
            }
            """);

        _output.WriteLine(result.CalorSource!);
        _output.WriteLine(result.EmittedCSharp!);

        // The width/sign/precision is preserved end-to-end.
        Assert.Contains(expectedInCSharp, result.EmittedCSharp);
        Assert.True(result.RoslynSuccess,
            "Numeric literal round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void FloatLiteral_NotWidenedToDouble_NoSeventeenDigitExpansion()
    {
        // The concrete C1 repro: 3.14f used to convert to §B{f} 3.140000104904175
        // → `double f = 3.14000...;`. It must stay a single-precision `3.14f`.
        var result = RoundTrip("""
            public class Precision
            {
                public float Pi()
                {
                    var f = 3.14f;
                    return f;
                }
            }
            """);

        _output.WriteLine(result.CalorSource!);
        _output.WriteLine(result.EmittedCSharp!);

        Assert.Contains("3.14f", result.CalorSource);
        Assert.DoesNotContain("SINGLE:", result.CalorSource);
        Assert.Contains("3.14f", result.EmittedCSharp);
        Assert.DoesNotContain("3.140000", result.EmittedCSharp);  // no widened double expansion
        Assert.True(result.RoslynSuccess,
            "Float precision round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void FloatLiteral_OverloadSelection_StaysSingle()
    {
        // Overload-selection context: Describe(3.14f) must keep binding the
        // float overload after the round trip, not silently rebind to double.
        var result = RoundTrip("""
            public class Overloads
            {
                public string Describe(float x) => "float";
                public string Describe(double x) => "double";
                public string Pick() => Describe(3.14f);
            }
            """);

        _output.WriteLine(result.EmittedCSharp!);
        // The argument keeps its `f` suffix, so overload resolution is unchanged.
        Assert.Contains("Describe(3.14f)", result.EmittedCSharp);
        Assert.True(result.RoslynSuccess,
            "Float overload round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void UnsignedIntLiteral_StaysUint_NotPromotedToLong()
    {
        // 4000000000u fits in a long, so the old bare-digit Calor emission
        // re-parsed it as `4000000000L` (long) — a silent signedness+width
        // change. The explicit U suffix keeps it uint.
        var result = RoundTrip("""
            public class U
            {
                public uint Big() { return 4000000000u; }
            }
            """);

        _output.WriteLine(result.CalorSource!);
        _output.WriteLine(result.EmittedCSharp!);
        Assert.Contains("4000000000U", result.CalorSource);
        Assert.DoesNotContain("UINT:", result.CalorSource);
        Assert.Contains("4000000000U", result.EmittedCSharp);
        Assert.DoesNotContain("4000000000L", result.EmittedCSharp);
        Assert.True(result.RoslynSuccess,
            "Unsigned literal round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    // ------------------------------------------------------------------
    // Switch labels and patterns (#774): unsupported shapes must never
    // broaden to wildcard — they escalate to member interop; typed
    // declaration / type-only patterns keep their runtime type test.
    // ------------------------------------------------------------------

    [Fact]
    public void Registry_TypePattern_IsFull()
    {
        Assert.Equal(SupportLevel.Full, FeatureSupport.GetSupportLevel("type-pattern"));
    }

    [Fact]
    public void DeclarationPattern_PreservesTypeTest_NotBroadenedToVar()
    {
        // `object o switch { string s => ... }` must keep the `string` test.
        // The old path collapsed `string s` to a bare `var s`, which matches
        // EVERY value and would steal the int/other arms.
        var result = RoundTrip("""
            public class Matcher
            {
                public int Describe(object o)
                {
                    return o switch
                    {
                        string s => s.Length,
                        int => -1,
                        _ => 0
                    };
                }
            }
            """);

        _output.WriteLine(result.CalorSource!);
        _output.WriteLine(result.EmittedCSharp!);

        // Calor keeps the type test natively.
        TestHelpers.AssertRawFraming(result.CalorSource, present: false);
        Assert.Empty(result.SemanticLosses);
        Assert.Contains("case string s →", result.CalorSource);
        Assert.Contains("case int _ →", result.CalorSource);

        // Emitted C# restores the real declaration/type patterns — the type
        // test survives and the arm is NOT broadened to `var s`.
        Assert.Contains("string s", result.EmittedCSharp);
        Assert.DoesNotContain("var s =>", result.EmittedCSharp);
        Assert.True(result.RoslynSuccess,
            "Type-pattern round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void DeclarationPattern_GenericType_RoundTripsThroughBothEmitters()
    {
        // The native generic pattern must survive the Calor parser too, so a
        // generic-typed declaration pattern keeps its type test end-to-end.
        var result = RoundTrip("""
            public class Box<T> { public T Value; }
            public class Matcher
            {
                public int Describe(object o)
                {
                    return o switch
                    {
                        Box<int> b => 1,
                        _ => 0
                    };
                }
            }
            """);

        _output.WriteLine(result.CalorSource!);
        _output.WriteLine(result.EmittedCSharp!);

        TestHelpers.AssertRawFraming(result.CalorSource, present: false);
        Assert.Empty(result.SemanticLosses);
        Assert.Contains("case Box<int> b →", result.CalorSource);
        // The generic type test is restored, not broadened to `var b`.
        Assert.Contains("Box<int> b", result.EmittedCSharp);
        Assert.True(result.RoslynSuccess,
            "Generic type-pattern round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void TypeOnlyPattern_PreservesTypeTest()
    {
        var result = RoundTrip("""
            public class Matcher
            {
                public string Kind(object o)
                {
                    return o switch
                    {
                        int => "int",
                        string => "string",
                        _ => "other"
                    };
                }
            }
            """);

        _output.WriteLine(result.CalorSource!);
        _output.WriteLine(result.EmittedCSharp!);

        TestHelpers.AssertRawFraming(result.CalorSource, present: false);
        Assert.Empty(result.SemanticLosses);
        Assert.Contains("case int _ →", result.CalorSource);
        Assert.Contains("case string _ →", result.CalorSource);
        // Type-only arms carry no binding.
        var arms = CSharpSyntaxTree.ParseText(result.EmittedCSharp!).GetRoot()
            .DescendantNodes().OfType<SwitchExpressionArmSyntax>().ToList();
        Assert.Collection(arms,
            arm => Assert.Equal("int", Assert.IsType<TypePatternSyntax>(arm.Pattern).Type.ToString()),
            arm => Assert.Equal("string", Assert.IsType<TypePatternSyntax>(arm.Pattern).Type.ToString()),
            arm => Assert.IsType<DiscardPatternSyntax>(arm.Pattern));
        Assert.True(result.RoslynSuccess,
            "Type-only-pattern round trip does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void PatternSwitchLabel_RelationalStatement_EscalatesInsteadOfWildcard()
    {
        var csharp = """
            public class Matcher
            {
                public string Classify(int x)
                {
                    switch (x)
                    {
                        case > 100:
                            return "big";
                        case 0:
                            return "zero";
                        default:
                            return "other";
                    }
                }
            }
            """;

        var result = Convert(csharp);

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        _output.WriteLine(result.CalorSource!);

        // Preserved verbatim — `case > 100:` semantics intact, never broadened.
        TestHelpers.AssertRawFraming(result.CalorSource);
        Assert.Contains("case > 100:", result.CalorSource);
        Assert.Contains(result.Context.Losses,
            l => l.Kind == ConversionLossKind.InteropPreserved);
    }

    // ------------------------------------------------------------------
    // #836 review fixes
    // ------------------------------------------------------------------

    [Fact]
    public void C1_PassthroughStatementPreservation_RawStatementSurvivesRoundTrip()
    {
        // #836 C1: the failed statement must survive without partial hoists.
        // Conditional expression hoisting now preserves the complete member.
        var csharp = """
            public class Acc
            {
                public int M(int x)
                {
                    int total = 0;
                    int y = (total += x) + (x >>> 2);
                    return total + y;
                }
            }
            """;

        var converter = new CSharpToCalorConverter(new ConversionOptions
        {
            Fidelity = ConversionFidelity.Lossy,
            ModuleName = "ConformanceTest",
            GracefulFallback = true,
            AutoGenerateIds = true,
            PassthroughOnError = true
        });
        var result = converter.Convert(csharp, "Conformance.cs");

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        _output.WriteLine(result.CalorSource!);

        // The statement survives inside the exact preserved member.
        TestHelpers.AssertRawFraming(result.CalorSource);
        var containingClass = Assert.Single(result.Ast!.Classes);
        Assert.Empty(containingClass.Methods);
        var block = Assert.Single(containingClass.InteropBlocks);
        var originalMethod = CSharpSyntaxTree.ParseText(csharp).GetRoot()
            .DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        Assert.Equal(originalMethod.ToFullString(), block.CSharpCode);
        Assert.Contains(">>> 2", result.CalorSource);
        Assert.DoesNotContain("(total + x)", result.CalorSource);

        // Ledger matches reality.
        var loss = Assert.Single(result.Context.Losses);
        Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
        Assert.Equal("conditional-expression-hoisting", loss.Feature);

        // Round trip: the raw statement text survives and the emitted C# compiles.
        var emitted = TestHelpers.CompileCalorToCSharp(result.CalorSource!);
        Assert.NotNull(emitted);
        _output.WriteLine(emitted!);
        Assert.Contains(">>> 2", emitted);
        var validation = Calor.Compiler.CodeGen.GeneratedCSharpCompiler.Validate(emitted!);
        Assert.True(validation.CompilationSuccess,
            "Round-tripped C# does not compile: " + string.Join("; ", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void C2_EscalationInsideActivePreprocessorBranch_NoDanglingDirective()
    {
        // #836 C2: a member escalating inside an active #if branch was wrapped
        // via ToFullString(), capturing the `#if` leading trivia with no
        // `#endif` → dangling directive inside §CSHARP → CS1027 on re-compile.
        var result = RoundTrip("""
            public class Cond
            {
            #if true
                public int Bad(int x)
                {
                    return x >>> 1;
                }
            #endif
                public int Good() { return 1; }
            }
            """);

        _output.WriteLine(result.CalorSource!);
        _output.WriteLine(result.EmittedCSharp!);

        // The escalated member is preserved without directive trivia.
        TestHelpers.AssertRawFraming(result.CalorSource);
        Assert.Contains(">>> 1", result.CalorSource);

        // And the round-tripped C# compiles (a dangling #if would be CS1027).
        Assert.True(result.RoslynSuccess,
            "Round-tripped C# does not compile: " + string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void M1_DisabledBranchMember_PreservedVerbatim_WithLoss()
    {
        // #836 M1: an unconvertible member in a DISABLED #if branch was
        // replaced by a renamed `_PP_Fallback_*` comment stub — original API
        // gone, zero losses, Success:true. It must be preserved verbatim and
        // ledgered.
        var csharp = """
            public class Cfg
            {
            #if DEBUG
                public int DebugOnly(int x)
                {
                    return x >>> 3;
                }
            #endif
                public int Always() { return 1; }
            }
            """;

        var result = Convert(csharp); // Production default → lossless §PP conversion path

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        _output.WriteLine(result.CalorSource!);

        // The disabled member's original text survives in the output…
        Assert.Contains(">>> 3", result.CalorSource);
        // …and the loss is ledgered.
        Assert.Contains(result.Context.Losses, l =>
            l.Kind == ConversionLossKind.InteropPreserved && l.Feature == "preprocessor-disabled");
    }

    [Fact]
    public void M2_EmitterSideRawFallback_IsCountedAsLoss()
    {
        // #836 M2: an unledgered emitter fallback must not claim zero losses.
        var csharp = """
            public class Test
            {
                public void M()
                {
                    int x = 0;
                    var r = __makeref(x);
                }
            }
            """;

        var result = Convert(csharp);

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        _output.WriteLine(result.CalorSource!);
        Assert.Contains("__makeref", result.CalorSource);

        var preservation = Assert.Single(result.Context.Losses);
        Assert.Equal(ConversionLossKind.InteropPreserved, preservation.Kind);
        Assert.Equal("typed-reference", preservation.Feature);
        TestHelpers.AssertRawFraming(result.CalorSource);

        // Re-emit the actual preserved AST with no visitor ledger to exercise
        // emitter-side recovery independently of the visitor's correct accounting.
        var emitted = new CalorEmitter().Emit(result.Ast!);
        var unledgered = new ConversionContext();
        CSharpToCalorConverter.ReconcileEmitterFallbacks(emitted, unledgered);
        var recovered = Assert.Single(unledgered.Losses);
        Assert.Equal(ConversionLossKind.EmitterFallback, recovered.Kind);
        CSharpToCalorConverter.ReconcileEmitterFallbacks(emitted, unledgered);
        Assert.Single(unledgered.Losses);
        CSharpToCalorConverter.ReconcileEmitterFallbacks(emitted, result.Context);
        Assert.Equal(preservation, Assert.Single(result.Context.Losses));
    }

    [Fact]
    public void M2_FullyNativeOutput_HasZeroEmitterFallbackLosses()
    {
        var result = Convert("""
            public class Clean
            {
                public int Add(int a, int b) { return a + b; }
            }
            """);

        Assert.True(result.Success);
        Assert.Empty(result.Context.Losses);
    }

    [Theory]
    [InlineData("public static object Probe() { int value = 7; var reference = __makeref(value); return System.TypedReference.ToObject(reference); }", "typed-reference")]
    [InlineData("public static int Probe() { int value = 7; return __refvalue(__makeref(value), int); }", "typed-reference")]
    [InlineData("public static System.Type Probe() { int value = 7; return __reftype(__makeref(value)); }", "typed-reference")]
    [InlineData("public static int Probe(__arglist) { return new System.ArgIterator(__arglist).GetRemainingCount(); }", "varargs")]
    [InlineData("public static void Probe(__arglist) { }", "varargs")]
    public void UnsupportedRuntimeReferences_PreserveTheCompleteMember(string member, string feature)
    {
        var csharp = $"public class RuntimeReferences {{ {member} }}";
        var original = CSharpSyntaxTree.ParseText(csharp).GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        foreach (var fidelity in new[] { ConversionFidelity.Lossy, ConversionFidelity.Lossless })
        {
            var result = new CSharpToCalorConverter(new ConversionOptions
            {
                Fidelity = fidelity,
                ModuleName = "ConformanceTest",
            }).Convert(csharp);
            Assert.True(result.Success, string.Join("; ", result.Issues.Select(issue => issue.Message)));
            var block = Assert.Single(Assert.Single(result.Ast!.Classes).InteropBlocks);
            Assert.Equal(original.ToFullString(), block.CSharpCode);
            Assert.Equal(feature, block.FeatureName);
            var loss = Assert.Single(result.Losses);
            Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
            Assert.Equal(feature, loss.Feature);
            Assert.Equal(1, result.Context.Stats.InteropBlocksEmitted);
            TestHelpers.AssertRawFraming(result.CalorSource);
            var emitted = TestHelpers.CompileCalorToCSharpWithDiagnostics(result.CalorSource!);
            Assert.NotNull(emitted.GeneratedCode);
            Assert.Empty(emitted.Diagnostics);
            foreach (var source in new[] { csharp, emitted.GeneratedCode })
            {
                var validation = TestHelpers.RoslynCompile(source);
                Assert.True(validation.CompilationSuccess,
                    string.Join("; ", validation.FormattedCompilationErrors));
            }
        }
    }

    [Fact]
    public void EscapedRuntimeIntrinsicName_RemainsANativeOrdinaryCall()
    {
        const string csharp = """
            public static class RuntimeIdentifiers
            {
                private static int @__makeref(int value) => value;
                public static int Probe() => @__makeref(7);
            }
            """;
        var result = Convert(csharp);
        Assert.True(result.Success, string.Join("; ", result.Issues.Select(issue => issue.Message)));
        Assert.Empty(result.Losses);
        TestHelpers.AssertRawFraming(result.CalorSource, present: false);
        var emitted = TestHelpers.CompileCalorToCSharpWithDiagnostics(result.CalorSource!);
        Assert.NotNull(emitted.GeneratedCode);
        Assert.Empty(emitted.Diagnostics);
        var validation = TestHelpers.RoslynCompile(emitted.GeneratedCode);
        Assert.True(validation.CompilationSuccess,
            string.Join("; ", validation.FormattedCompilationErrors));
    }

    [Fact]
    public void TypedReferencePreservation_DoesNotConferPureCallableAuthority()
    {
        const string csharp = """
            public static class RuntimeReferences
            {
                private static int Probe()
                {
                    int value = 7;
                    return __refvalue(__makeref(value), int);
                }
                public static int Caller() => Probe();
            }
            """;
        var result = Convert(csharp);
        Assert.True(result.Success, string.Join("; ", result.Issues.Select(issue => issue.Message)));
        Assert.Single(Assert.Single(result.Ast!.Classes).InteropBlocks);
        // 0.30: the converter declares ! unknown rather than claiming pure; the
        // output compiles and the public caller's row stays unknown, never pure.
        var compiled = Calor.Compiler.Program.Compile(result.CalorSource!, "runtime-references.calr");
        Assert.False(compiled.HasErrors, string.Join("; ", compiled.Diagnostics.Errors.Select(e => e.Message)));
        var caller = Assert.Single(Assert.Single(result.Ast!.Classes).Methods, method => method.Name == "Caller");
        Assert.True(caller.Effects!.IsUnknown, result.CalorSource);
    }

    [Fact]
    public void CharLiteral_LoneSurrogate_RoundTripsNatively()
    {
        var csharp = """
            public class Chars
            {
                public char High()
                {
                    return '\uD83D';
                }
            }
            """;

        var result = RoundTrip(csharp);
        _output.WriteLine(result.CalorSource!);

        TestHelpers.AssertRawFraming(result.CalorSource, present: false);
        Assert.Contains("'\\ud83d'", result.CalorSource, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("�", result.CalorSource);
        Assert.True(result.RoslynSuccess, string.Join("; ", result.RoslynErrors));
    }

    [Fact]
    public void PatternSwitchLabel_EscalatesInsteadOfWildcard()
    {
        var csharp = """
            public class Matcher
            {
                public string Classify(int x)
                {
                    switch (x)
                    {
                        case > 100:
                            return "big";
                        case 0:
                            return "zero";
                        default:
                            return "other";
                    }
                }
            }
            """;

        var result = Convert(csharp);

        Assert.True(result.Success, string.Join("; ", result.Issues.Select(i => i.Message)));
        _output.WriteLine(result.CalorSource!);

        // The member is preserved verbatim — `case > 100:` semantics intact.
        TestHelpers.AssertRawFraming(result.CalorSource);
        Assert.Contains("case > 100:", result.CalorSource);
        Assert.Contains(result.Context.Losses,
            l => l.Kind == ConversionLossKind.InteropPreserved);
    }

    [Theory]
    [InlineData(
        "public interface IWorker { void Work() { System.Console.WriteLine(\"work\"); } }",
        "interface-method-semantics",
        "void Work()")]
    [InlineData(
        "public interface IParser { static abstract int Parse(string value); }",
        "interface-method-semantics",
        "static abstract int Parse")]
    [InlineData(
        "public interface IWorker { private void Trace() { } }",
        "interface-method-semantics",
        "private void Trace")]
    [InlineData(
        "public interface IEvents { event System.Action Changed; }",
        "interface-member",
        "event System.Action Changed")]
    [InlineData(
        "public interface IContainer { class Nested { } }",
        "interface-member",
        "class Nested")]
    [InlineData(
        "internal interface IHidden { void M(); }",
        "interface-semantics",
        "internal interface IHidden")]
    [InlineData(
        "public partial interface IPartial { void M(); }",
        "interface-semantics",
        "partial interface IPartial")]
    public void NonRepresentableInterfaceContract_PreservesWholeInterface(
        string csharp,
        string feature,
        string originalSyntax)
    {
        var conversion = Convert(csharp);
        var roundTrip = RoundTrip(csharp);

        if (csharp.StartsWith("internal interface ", StringComparison.Ordinal))
        {
            // Internal visibility is now representable without interop.
            TestHelpers.AssertRawFraming(conversion.CalorSource, present: false);
            var contract = Assert.Single(conversion.Ast!.Interfaces);
            Assert.Equal(Visibility.Internal, contract.Visibility);
            Assert.Equal("IHidden", contract.Name);
            Assert.Equal("M", Assert.Single(contract.Methods).Name);
            Assert.Contains("interface IHidden internal", conversion.CalorSource);
            Assert.Empty(conversion.Losses);
        }
        else
        {
            TestHelpers.AssertRawFraming(conversion.CalorSource);
            Assert.Contains(originalSyntax, conversion.CalorSource);
            Assert.Empty(conversion.Ast!.Interfaces);
            var loss = Assert.Single(conversion.Losses.Where(item =>
                item.Feature == feature));
            Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
        }
        Assert.DoesNotContain(conversion.Losses, item =>
            item.Kind == ConversionLossKind.Dropped);
        Assert.Contains(originalSyntax, roundTrip.EmittedCSharp);
        Assert.True(roundTrip.RoslynSuccess,
            string.Join("; ", roundTrip.RoslynErrors));
    }

    [Fact]
    public void AbstractPublicInterfaceSignatures_RemainNative()
    {
        var result = Convert("""
            public interface IContract
            {
                void Run();
                int Value { get; }
                int this[int index] { get; }
            }
            """);

        Assert.Contains("interface IContract", result.CalorSource);
        Assert.Equal("IContract", Assert.Single(result.Ast!.Interfaces).Name);
        TestHelpers.AssertRawFraming(result.CalorSource, present: false);
        Assert.Empty(result.Losses);
    }

    [Theory]
    [InlineData(
        "public async System.Threading.Tasks.Task Read(System.Collections.Generic.IAsyncEnumerable<int> items) { await foreach (var item in items) { System.Console.WriteLine(item); } }",
        "await-foreach",
        "await foreach")]
    [InlineData(
        "public async System.Threading.Tasks.Task Use(System.IAsyncDisposable resource) { await using (resource) { } }",
        "await-using",
        "await using (resource)")]
    [InlineData(
        "public async System.Threading.Tasks.Task Use(System.IAsyncDisposable resource) { await using var owned = resource; System.Console.WriteLine(owned); }",
        "await-using",
        "await using var owned")]
    [InlineData(
        "public void Use(System.IDisposable resource) { using var owned = resource; void Local() { } Local(); }",
        "using-declaration",
        "using var owned")]
    [InlineData(
        "public void Update(scoped ref int value) { value++; }",
        "scoped-parameter",
        "scoped ref int value")]
    public void MemberLifetimeOrRefSafetySemantics_PreserveWholeMember(
        string member,
        string feature,
        string originalSyntax)
    {
        var csharp = $"public class Container {{ {member} }}";
        var conversion = Convert(csharp);
        var roundTrip = RoundTrip(csharp);

        Assert.Contains("class Container", conversion.CalorSource);
        TestHelpers.AssertRawFraming(conversion.CalorSource);
        Assert.Contains(originalSyntax, conversion.CalorSource);
        var containingClass = Assert.Single(conversion.Ast!.Classes);
        Assert.Empty(containingClass.Methods);
        var block = Assert.Single(containingClass.InteropBlocks);
        var originalMethod = CSharpSyntaxTree.ParseText(csharp).GetRoot()
            .DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        Assert.Equal(originalMethod.ToFullString(), block.CSharpCode);
        var loss = Assert.Single(conversion.Losses.Where(item =>
            item.Feature == feature));
        Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
        Assert.DoesNotContain(conversion.Losses, item =>
            item.Kind == ConversionLossKind.Dropped);
        Assert.Contains(originalSyntax, roundTrip.EmittedCSharp);
        Assert.True(roundTrip.RoslynSuccess,
            string.Join("; ", roundTrip.RoslynErrors));
    }

    [Theory]
    [InlineData("using var owned = resource;")]
    [InlineData("using System.IDisposable first = resource, second = first; System.Console.WriteLine(second);")]
    [InlineData("if (resource != null) { using var owned = resource; System.Console.WriteLine(owned); } System.Console.WriteLine(resource);")]
    public void UsingDeclarations_NestRemainingStatements(string body)
    {
        var source = $"public class Container {{ public void Use(System.IDisposable resource) {{ {body} }} }}";
        var conversion = new CSharpToCalorConverter(new ConversionOptions()).Convert(source);
        Assert.Empty(conversion.Losses);
        Assert.Contains("using ", conversion.CalorSource);
        var roundTrip = RoundTrip(source);
        Assert.True(roundTrip.RoslynSuccess, string.Join("; ", roundTrip.RoslynErrors));
        Assert.NotNull(roundTrip.EmittedCSharp);
        var method = CSharpSyntaxTree.ParseText(roundTrip.EmittedCSharp).GetRoot()
            .DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var resources = method.DescendantNodes().OfType<UsingStatementSyntax>().ToArray();
        Assert.Equal(body.Contains("second") ? 2 : 1, resources.Length);
        if (resources.Length == 2)
            Assert.Same(resources[0], resources[1].Ancestors().OfType<UsingStatementSyntax>().Single());
        if (body.StartsWith("if", StringComparison.Ordinal))
            Assert.IsType<ExpressionStatementSyntax>(method.Body!.Statements.Last());
    }

    [Fact]
    public void UsingDeclaration_TopLevelStatementsStayInsideTheResourceScope()
    {
        const string source = """
            using var stream = new System.IO.MemoryStream();
            stream.ToArray().GetLength(0);
            """;
        var conversion = new CSharpToCalorConverter(new ConversionOptions()).Convert(source);
        Assert.Empty(conversion.Losses);
        var main = Assert.Single(conversion.Ast!.Functions);
        var resource = Assert.IsType<UsingStatementNode>(Assert.Single(main.Body));
        var statement = Assert.IsType<ExpressionStatementNode>(Assert.Single(resource.Body));
        Assert.IsType<ExpressionCallNode>(statement.Expression);
    }

    [Fact]
    public void UsingDeclaration_ConditionalAcquisitionPreservesTheEnclosingScope()
    {
        const string source = """
            public class C
            {
                public void Use(System.IDisposable resource)
                {
            #if !DISABLED
                    using var owned = resource;
            #endif
                    System.Console.WriteLine(resource);
                }
            }
            """;
        var conversion = new CSharpToCalorConverter(new ConversionOptions()).Convert(source);
        var block = Assert.Single(Assert.Single(conversion.Ast!.Classes).InteropBlocks);
        var method = CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        Assert.Equal(method.ToFullString(), block.CSharpCode);
        Assert.Contains(conversion.Losses, loss => loss.Feature == "using-declaration");
    }

    [Theory]
    [InlineData("public ref struct Buffer { public int Value; }", "ref-struct", "§CL{")]
    [InlineData("file class LocalClass { }", "file-scoped-type", "§CL{")]
    [InlineData("file struct LocalStruct { }", "file-scoped-type", "§CL{")]
    [InlineData("file interface ILocal { void M(); }", "file-scoped-type", "§IFACE{")]
    [InlineData("file enum LocalKind { One }", "file-scoped-type", "§EN{")]
    public void UnsupportedTypeSemantics_PreserveWholeType(
        string csharp,
        string feature,
        string nativeMarker)
    {
        var conversion = Convert(csharp);
        var roundTrip = RoundTrip(csharp);

        TestHelpers.AssertRawFraming(conversion.CalorSource);
        Assert.Contains(csharp, conversion.CalorSource);
        Assert.DoesNotContain(nativeMarker, conversion.CalorSource);
        var loss = Assert.Single(conversion.Losses.Where(item =>
            item.Feature == feature));
        Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
        Assert.DoesNotContain(conversion.Losses, item =>
            item.Kind == ConversionLossKind.Dropped);
        Assert.Contains(csharp, roundTrip.EmittedCSharp);
        Assert.True(roundTrip.RoslynSuccess,
            string.Join("; ", roundTrip.RoslynErrors));
    }

    [Theory]
    [InlineData(
        "public delegate T Factory<T>(T value) where T : class;",
        "delegate T Factory<T>")]
    [InlineData(
        "[System.Obsolete] public delegate void Legacy(int value);",
        "[System.Obsolete] public delegate void Legacy")]
    [InlineData(
        "internal delegate void Hidden();",
        "internal delegate void Hidden")]
    [InlineData(
        "file delegate void LocalDelegate();",
        "file delegate void LocalDelegate")]
    [InlineData(
        "public delegate ref int RefFactory();",
        "delegate ref int RefFactory")]
    public void NonRepresentableDelegate_PreservesExactDeclaration(
        string csharp,
        string originalSyntax)
    {
        var conversion = Convert(csharp);
        var roundTrip = RoundTrip(csharp);
        var expectedFeature = csharp.StartsWith("file ", StringComparison.Ordinal)
            ? "file-scoped-type"
            : "delegate-semantics";

        TestHelpers.AssertRawFraming(conversion.CalorSource);
        Assert.Contains(originalSyntax, conversion.CalorSource);
        Assert.DoesNotContain("§DEL{", conversion.CalorSource);
        var loss = Assert.Single(conversion.Losses.Where(item =>
            item.Feature == expectedFeature));
        Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
        Assert.DoesNotContain(conversion.Losses, item =>
            item.Kind == ConversionLossKind.Dropped);
        Assert.Contains(originalSyntax, roundTrip.EmittedCSharp);
        Assert.True(roundTrip.RoslynSuccess,
            string.Join("; ", roundTrip.RoslynErrors));
    }

    [Fact]
    public void DocumentationComments_ArePreservedWhenEnabled()
    {
        var result = Convert("""
            /// <summary>Important contract.</summary>
            public class Documented { }
            """);

        Assert.Contains("// Important contract.", result.CalorSource);
        Assert.Contains("Important contract.", result.CalorSource);
    }

    [Fact]
    public void DocumentationComments_AreOmittedWhenDisabled()
    {
        var result = Convert("""
            /// <summary>Important contract.</summary>
            public class Documented { }
            """, preserveDocumentationComments: false);

        Assert.DoesNotContain("// Important contract.", result.CalorSource);
        Assert.DoesNotContain("Important contract.", result.CalorSource);
    }

    [Fact]
    public void PreserveCommentsCompatibilityAlias_DoesNotPromiseOrdinaryComments()
    {
        var converter = new CSharpToCalorConverter(new ConversionOptions
        {
            PreserveComments = true,
            Fidelity = ConversionFidelity.Lossy,
            GracefulFallback = true
        });
        var result = converter.Convert("""
            // ordinary implementation note
            public class Plain { }
            """);

        Assert.DoesNotContain("ordinary implementation note", result.CalorSource);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void DocumentationCommentOption_AppliesToInteropDeclarations(
        bool preserve,
        bool insideNamespace)
    {
        var declaration = """
            /// <summary>Interop contract.</summary>
            internal interface IInterop { void M(); }
            """;
        var csharp = insideNamespace
            ? $$"""
                namespace N
                {
                {{string.Join(
                    Environment.NewLine,
                    declaration.Split(Environment.NewLine)
                        .Select(line => "    " + line))}}
                }
                """
            : declaration;

        var result = Convert(
            csharp,
            preserveDocumentationComments: preserve);

        Assert.NotNull(result.CalorSource);
        TestHelpers.AssertRawFraming(result.CalorSource, present: false);
        Assert.Equal(Visibility.Internal, Assert.Single(result.Ast!.Interfaces).Visibility);
        Assert.Contains("interface IInterop internal", result.CalorSource);
        Assert.Empty(result.Losses);
        Assert.Equal(
            preserve,
            result.CalorSource!.Contains(
                "Interop contract.",
                StringComparison.Ordinal));
    }

    [Fact]
    public void NestedRefStruct_PreservesOnlyNestedDeclaration()
    {
        var csharp = """
            public class Outer
            {
                public int Value() => 1;
                public ref struct Buffer { public int Value; }
            }
            """;

        var result = Convert(csharp);

        Assert.Contains("class Outer", result.CalorSource);
        TestHelpers.AssertRawFraming(result.CalorSource);
        Assert.Contains("ref struct Buffer", result.CalorSource);
        Assert.Contains("func Value ()", result.CalorSource);
        Assert.Equal("Value", Assert.Single(Assert.Single(result.Ast!.Classes).Methods).Name);
        var loss = Assert.Single(result.Losses.Where(item =>
            item.Feature == "ref-struct"));
        Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
    }

    [Theory]
    [InlineData("file class Local { }")]
    [InlineData("file struct Local { }")]
    [InlineData("file enum Local { One }")]
    public void NestedFileLocalDeclaration_NeverEmitsNatively(
        string nestedDeclaration)
    {
        var csharp = $"public class Outer {{ {nestedDeclaration} }}";

        var result = Convert(csharp);

        Assert.Contains("class Outer", result.CalorSource);
        Assert.Empty(Assert.Single(result.Ast!.Classes).NestedClasses);
        TestHelpers.AssertRawFraming(result.CalorSource);
        Assert.Contains(nestedDeclaration, result.CalorSource);
        var loss = Assert.Single(result.Losses.Where(item =>
            item.Feature == "file-scoped-type"));
        Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DocumentationCommentOption_AppliesToConditionalInterop(
        bool preserve)
    {
        var csharp = """
            public class Container
            {
            #if FEATURE
                /// <summary>Conditional contract.</summary>
                public ref struct Buffer { }
            #endif
            }
            """;

        var result = Convert(
            csharp,
            symbols: ["FEATURE"],
            preserveDocumentationComments: preserve);

        TestHelpers.AssertRawFraming(result.CalorSource);
        Assert.Equal(
            preserve,
            result.CalorSource!.Contains(
                "Conditional contract.",
                StringComparison.Ordinal));
    }
}
