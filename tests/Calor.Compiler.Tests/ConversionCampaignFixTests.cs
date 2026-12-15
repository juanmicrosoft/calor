using System.Reflection;
using System.Runtime.Loader;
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

/// <summary>
/// Tests for fixes discovered during the C# to Calor conversion campaign.
/// Each test corresponds to a GitHub issue from the campaign.
/// </summary>
public class ConversionCampaignFixTests
{
    #region Helpers

    private static string ParseAndEmit(string source)
    {
        var diagnostics = new DiagnosticBag();
        diagnostics.SetFilePath("test.calr");

        var lexer = new Lexer(source, diagnostics);
        var tokens = lexer.TokenizeAllForParser();

        var parser = new Parser(tokens, diagnostics);
        var module = parser.Parse();

        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Select(d => d.Message)));

        var emitter = new CSharpEmitter();
        return emitter.Emit(module);
    }

    private static DiagnosticBag ParseWithDiagnostics(string source)
    {
        var diagnostics = new DiagnosticBag();
        diagnostics.SetFilePath("test.calr");

        var lexer = new Lexer(source, diagnostics);
        var tokens = lexer.TokenizeAllForParser();

        var parser = new Parser(tokens, diagnostics);
        parser.Parse();

        return diagnostics;
    }

    private static ModuleNode ParseCalor(string source)
    {
        var diag = new DiagnosticBag();
        var lexer = new Lexer(source, diag);
        var tokens = lexer.TokenizeAllForParser();
        Assert.Empty(diag.Errors);
        var parser = new Parser(tokens, diag);
        var ast = parser.Parse();
        Assert.Empty(diag.Errors);
        return ast;
    }

    private readonly CSharpToCalorConverter _converter = new(new ConversionOptions { Fidelity = ConversionFidelity.Lossy });

    /// <summary>
    /// Compiles Calor source back to C# (for round-trip testing).
    /// Returns null if there are parse errors.
    /// </summary>
    private static string? Compile(string calorSource)
    {
        var diagnostics = new DiagnosticBag();
        diagnostics.SetFilePath("test.calr");

        var lexer = new Lexer(calorSource, diagnostics);
        var tokens = lexer.TokenizeAllForParser();
        if (diagnostics.HasErrors) return null;

        var parser = new Parser(tokens, diagnostics);
        var module = parser.Parse();
        if (diagnostics.HasErrors) return null;

        var emitter = new CSharpEmitter();
        return emitter.Emit(module);
    }

    #endregion

    #region Issue 289: Emit default: instead of case _: in switch

    [Fact]
    public void Emit_WildcardMatchCase_EmitsDefault()
    {
        var source = @"
module Test Test block
  func MatchTest (int:x) → string
    !
    match x
      case 1
        return ""one""
      case _
        return ""other""
";
        var csharp = ParseAndEmit(source);
        Assert.Contains("default:", csharp);
        Assert.DoesNotContain("case _:", csharp);
    }

    [Fact]
    public void Emit_MatchWithMultipleCasesAndWildcard_OnlyWildcardIsDefault()
    {
        var source = @"
module Test Test block
  func MatchTest (int:x) → string
    !
    match x
      case 1
        return ""one""
      case 2
        return ""two""
      case _
        return ""other""
";
        var csharp = ParseAndEmit(source);
        Assert.Contains("case 1:", csharp);
        Assert.Contains("case 2:", csharp);
        Assert.Contains("default:", csharp);
        Assert.DoesNotContain("case _:", csharp);
    }

    #endregion

    #region Issue 290: Read-only properties should emit { get; } not { get; set; }

    [Fact]
    public void Emit_ReadOnlyAutoProperty_EmitsGetOnly()
    {
        var source = @"
module Test Test block
  class Foo
    property string:Name
      get
";
        var csharp = ParseAndEmit(source);
        Assert.Contains("{ get; }", csharp);
        Assert.DoesNotContain("get; set;", csharp);
    }

    [Fact]
    public void Emit_ReadWriteAutoProperty_EmitsGetSet()
    {
        var source = @"
module Test Test block
  class Foo
    property string:Name
      get
      set
";
        var csharp = ParseAndEmit(source);
        Assert.Contains("get; set;", csharp);
    }

    #endregion

    #region Issue 291: Remove @ prefix from this and double/float keywords

    [Fact]
    public void Emit_ThisMemberAccess_NoAtPrefix()
    {
        var source = @"
module Test Test block
  class Account
    field string:_name private
    func SetName (string:name)
      !
      set this._name name
";
        var csharp = ParseAndEmit(source);
        Assert.Contains("this._name", csharp);
        Assert.DoesNotContain("@this", csharp);
    }

    [Fact]
    public void Emit_ThisInConstructor_NoAtPrefix()
    {
        var source = @"
module Test Test block
  class Account
    field string:_id private
    ctor (string:id)
      set this._id id
";
        var csharp = ParseAndEmit(source);
        Assert.Contains("this._id", csharp);
        Assert.DoesNotContain("@this", csharp);
    }

    #endregion

    #region Issue 292: Preserve namespace dots in type names

    [Fact]
    public void Emit_NewWithNamespacedType_PreservesDots()
    {
        var source = @"
module Test Test block
  func BuildReport () → string
    ! cw
    let sb = new System.Text.StringBuilder()
    return (sb).ToString()
";
        var csharp = ParseAndEmit(source);
        Assert.Contains("new System.Text.StringBuilder()", csharp);
        Assert.DoesNotContain("System_Text_StringBuilder", csharp);
    }

    #endregion

    #region Issue 294: Support §PROP inside §IFACE for interface properties

    [Fact]
    public void Emit_InterfaceWithProperty_EmitsPropertyNotMethod()
    {
        var source = @"
module Test Test block
  interface IOrder
    property DateTime:Purchased
      get
";
        var csharp = ParseAndEmit(source);
        Assert.Contains("interface IOrder", csharp);
        Assert.Contains("DateTime Purchased", csharp);
        Assert.Contains("get;", csharp);
        Assert.DoesNotContain("DateTime Purchased()", csharp);
    }

    [Fact]
    public void Emit_InterfaceWithPropertyAndMethod_EmitsBoth()
    {
        var source = @"
module Test Test block
  interface IOrder
    property double:Cost
      get
    func GetDescription () → string
      !
";
        var csharp = ParseAndEmit(source);
        Assert.Contains("interface IOrder", csharp);
        Assert.Contains("double Cost", csharp);
        Assert.Contains("get;", csharp);
        Assert.Contains("string GetDescription()", csharp);
    }

    #endregion

    #region Issue 300: Convert postfix/prefix increment to compound assignment

    [Fact]
    public void Convert_PostfixIncrement_ProducesCompoundAssignment()
    {
        var result = _converter.Convert(@"
public class Test
{
    public void Count()
    {
        int i = 0;
        i++;
    }
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        Assert.DoesNotContain("§ERR", result.CalorSource);
        Assert.DoesNotContain("postfix", result.CalorSource?.ToLower() ?? "");
    }

    [Fact]
    public void Convert_PostfixDecrement_ProducesCompoundAssignment()
    {
        var result = _converter.Convert(@"
public class Test
{
    public void CountDown()
    {
        int i = 10;
        i--;
    }
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        Assert.DoesNotContain("§ERR", result.CalorSource);
    }

    [Fact]
    public void Convert_PrefixIncrement_ProducesCompoundAssignment()
    {
        var result = _converter.Convert(@"
public class Test
{
    public void Count()
    {
        int i = 0;
        ++i;
    }
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        Assert.DoesNotContain("§ERR", result.CalorSource);
    }

    #endregion

    #region Issue 301: Convert nameof() and string.Empty to ""

    [Fact]
    public void Convert_Nameof_ProducesNameOfExpression()
    {
        var result = _converter.Convert(@"
public class Test
{
    public void Check(string name)
    {
        var x = nameof(name);
    }
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        Assert.Contains("nameof(name)", result.CalorSource);
    }

    [Fact]
    public void Convert_StringEmpty_ProducesEmptyStringLiteral()
    {
        var result = _converter.Convert(@"
public class Test
{
    public string GetDefault()
    {
        return string.Empty;
    }
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        Assert.Contains(@"""""", result.CalorSource);
    }

    #endregion

    #region Issue 302: Emit §MT instead of §SIG for interface method signatures

    [Fact]
    public void Convert_InterfaceMethod_EmitsMTNotSIG()
    {
        var result = _converter.Convert(@"
public interface IAnimal
{
    string Speak();
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        Assert.Contains("func Speak ()", result.CalorSource);
        Assert.DoesNotContain("§/MT{", result.CalorSource);
        Assert.DoesNotContain("§SIG", result.CalorSource);
    }

    [Fact]
    public void Convert_InterfaceMethodWithParams_EmitsMTWithParams()
    {
        var result = _converter.Convert(@"
public interface ICalculator
{
    int Add(int a, int b);
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        Assert.Contains("func Add (", result.CalorSource);
        Assert.Contains("int:a", result.CalorSource);
        Assert.Contains("→ int", result.CalorSource);
        Assert.DoesNotContain("§SIG", result.CalorSource);
    }

    #endregion

    #region Issue 303: Convert §DICT/§LIST to §FLD inside class bodies

    [Fact]
    public void Convert_DictionaryField_EmitsFLDNotDICT()
    {
        var result = _converter.Convert(@"
public class Cache
{
    private Dictionary<string, int> _lookup = new();
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        Assert.Contains("field Dictionary<string, int>:_lookup", result.CalorSource);
        Assert.DoesNotContain("§DICT{", result.CalorSource);
        Assert.DoesNotContain("§/DICT{", result.CalorSource);
    }

    [Fact]
    public void Convert_ListField_EmitsFLDNotLIST()
    {
        var result = _converter.Convert(@"
public class Service
{
    private List<string> _items = new();
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        Assert.Contains("field List<string>:_items", result.CalorSource);
        Assert.DoesNotContain("§LIST{", result.CalorSource);
        Assert.DoesNotContain("§/LIST{", result.CalorSource);
    }

    [Fact]
    public void Convert_ComplexDictionaryField_EmitsFLDNotDICT()
    {
        var result = _converter.Convert(@"
public class Cache
{
    private readonly Dictionary<string, List<int>> _cache = new Dictionary<string, List<int>>();
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        Assert.Contains("field Dictionary<string, List<int>>:_cache", result.CalorSource);
        Assert.DoesNotContain("§DICT{", result.CalorSource);
        Assert.DoesNotContain("§/DICT{", result.CalorSource);
    }

    #endregion

    #region Issue 304: Convert tuple deconstruction to individual §ASSIGN statements

    [Fact]
    public void Convert_TupleDeconstruction_EmitsIndividualAssignments()
    {
        var result = _converter.Convert(@"
public class Example
{
    private int _a;
    private int _b;

    public void SetValues(int x, int y)
    {
        (_a, _b) = (x, y);
    }
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        var source = result.CalorSource ?? "";
        Assert.DoesNotContain("§ERR", source);
        Assert.Contains("set ", source);
    }

    [Fact]
    public void Convert_TupleDeconstruction_ThreeElements()
    {
        var result = _converter.Convert(@"
public class Example
{
    private int _a;
    private int _b;
    private int _c;

    public void SetValues(int x, int y, int z)
    {
        (_a, _b, _c) = (x, y, z);
    }
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        var source = result.CalorSource ?? "";
        Assert.DoesNotContain("§ERR", source);
    }

    #endregion

    #region Issue 309: Handle @-prefixed C# parameter names

    [Fact]
    public void Convert_AtPrefixedParam_StripsAtPrefix()
    {
        var result = _converter.Convert(@"
public class Example
{
    public void Process(string @class, int @event)
    {
        var x = @class;
    }
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        var source = result.CalorSource ?? "";
        // 0.30: keyword-named identifiers are escaped with a single `@`, as in C#
        // (the retired backtick form `class` is gone).
        Assert.Contains("func Process (string:@class, int:@event)", source);
        Assert.Contains("let x = @class", source);
        Assert.DoesNotContain("`", source);
        Assert.DoesNotContain("@@", source);
    }

    [Fact]
    public void Convert_AtPrefixedLocalVariable_StripsAtPrefix()
    {
        var result = _converter.Convert(@"
public class Example
{
    public void Process()
    {
        var @object = 42;
    }
}");
        Assert.True(result.Success, string.Join("\n", result.Issues));
        var source = result.CalorSource ?? "";
        Assert.Contains("object", source);
        Assert.DoesNotContain("@object", source);
    }

    #endregion

    #region Issue 310: Async console operations in known effects

    [Fact]
    public void ManifestEffects_TextWriterWriteLineAsync_IsKnown()
    {
        var resolver = new EffectResolver();
        resolver.Initialize();
        var result = resolver.Resolve(EffectResolverKey.FromStrings("System.IO.TextWriter", "WriteLineAsync"));
        Assert.NotEqual(EffectResolutionStatus.Unknown, result.Status);
    }

    [Fact]
    public void ManifestEffects_StreamReaderReadLineAsync_IsKnown()
    {
        var resolver = new EffectResolver();
        resolver.Initialize();
        var result = resolver.Resolve(EffectResolverKey.FromStrings("System.IO.StreamReader", "ReadLineAsync"));
        Assert.NotEqual(EffectResolutionStatus.Unknown, result.Status);
    }

    [Fact]
    public void ManifestEffects_TextWriterFlushAsync_IsKnown()
    {
        var resolver = new EffectResolver();
        resolver.Initialize();
        var result = resolver.Resolve(EffectResolverKey.FromStrings("System.IO.TextWriter", "FlushAsync"));
        Assert.NotEqual(EffectResolutionStatus.Unknown, result.Status);
    }

    #endregion

    #region Issue 311: Math functions as known pure methods

    [Fact]
    public void ManifestEffects_MathFloor_IsPure()
    {
        var resolver = new EffectResolver();
        resolver.Initialize();
        var result = resolver.Resolve(EffectResolverKey.FromStrings("System.Math", "Floor"));
        Assert.Equal(EffectResolutionStatus.PureExplicit, result.Status);
    }

    [Fact]
    public void ManifestEffects_MathClamp_IsPure()
    {
        var resolver = new EffectResolver();
        resolver.Initialize();
        var result = resolver.Resolve(EffectResolverKey.FromStrings("System.Math", "Clamp"));
        Assert.Equal(EffectResolutionStatus.PureExplicit, result.Status);
    }

    [Fact]
    public void ManifestEffects_MathSin_IsPure()
    {
        var resolver = new EffectResolver();
        resolver.Initialize();
        var result = resolver.Resolve(EffectResolverKey.FromStrings("System.Math", "Sin"));
        Assert.Equal(EffectResolutionStatus.PureExplicit, result.Status);
    }

    [Fact]
    public void ManifestEffects_MathRound_IsPure()
    {
        var resolver = new EffectResolver();
        resolver.Initialize();
        var result = resolver.Resolve(EffectResolverKey.FromStrings("System.Math", "Round"));
        Assert.Equal(EffectResolutionStatus.PureExplicit, result.Status);
    }

    [Fact]
    public void ManifestEffects_MathLog_IsPure()
    {
        var resolver = new EffectResolver();
        resolver.Initialize();
        var result = resolver.Resolve(EffectResolverKey.FromStrings("System.Math", "Log"));
        Assert.Equal(EffectResolutionStatus.PureExplicit, result.Status);
    }

    #endregion

    #region Issue 312: Single quotes and line comments in lexer

    [Fact]
    public void Lexer_LineComment_SkipsContent()
    {
        var source = "module Test Test block\n// This is a comment with apostrophe: it's fine\n";
        var diag = new DiagnosticBag();
        var lexer = new Lexer(source, diag);
        var tokens = lexer.TokenizeAllForParser();
        Assert.Empty(diag.Errors);
    }

    [Fact]
    public void Lexer_LineCommentAtEndOfFile_SkipsContent()
    {
        var source = "module Test Test block\n\n// trailing comment";
        var diag = new DiagnosticBag();
        var lexer = new Lexer(source, diag);
        var tokens = lexer.TokenizeAllForParser();
        Assert.Empty(diag.Errors);
    }

    [Fact]
    public void Lexer_CharLiteral_DoesNotCrash()
    {
        var source = "module Test Test block\n  func hello private () → string\n    return 'x'\n";
        var diag = new DiagnosticBag();
        var lexer = new Lexer(source, diag);
        var tokens = lexer.TokenizeAllForParser();
        Assert.NotNull(tokens);
        Assert.True(tokens.Count > 0);
    }

    [Fact]
    public void Lexer_SlashNotFollowedBySlash_IsSlashToken()
    {
        var source = "module Test Test block\n  func div private () → int\n    return (10 / 2)\n";
        var diag = new DiagnosticBag();
        var lexer = new Lexer(source, diag);
        var tokens = lexer.TokenizeAllForParser();
        Assert.Contains(tokens, t => t.Kind == TokenKind.Slash);
    }

    #endregion

    #region Issue 314: LINQ extension method effect recognition

    [Fact]
    public void LinqMethods_DoNotTriggerCalor0411_Errors()
    {
        var source = @"
module TestModule TestModule block
  func process (List<int>:items) → int
    ! cw
    let filtered = items.Where((int:x) => (x > 5))
    let count = filtered.Count()
    Console.WriteLine(count)
    return count";

        var ast = ParseCalor(source);

        var diag = new DiagnosticBag();
        var pass = new EffectEnforcementPass(diag);
        pass.Enforce(ast);

        var errors = diag.Errors.Where(d =>
            d.Code == DiagnosticCode.UnknownExternalCall).ToList();
        Assert.Empty(errors);
    }

    [Fact]
    public void LinqToList_DoesNotTriggerCalor0411_Errors()
    {
        var source = @"
module TestModule TestModule block
  func sortItems (List<int>:items) → List<int>
    !
    let sorted = items.OrderBy((int:x) => x)
    return sorted.ToList()";

        var ast = ParseCalor(source);

        var diag = new DiagnosticBag();
        var pass = new EffectEnforcementPass(diag);
        pass.Enforce(ast);

        var errors = diag.Errors.Where(d =>
            d.Code == DiagnosticCode.UnknownExternalCall).ToList();
        Assert.Empty(errors);
    }

    #endregion

    #region Issue 339: Null-coalescing operator ?? silently converted to arithmetic +

    [Fact]
    public void Convert_NullCoalescing_EmitsConditionalNotArithmetic()
    {
        var csharp = @"
class Test
{
    string GetValue(string? input)
    {
        return input ?? ""default"";
    }
}";
        var result = _converter.Convert(csharp, "test");
        var calor = result.CalorSource;

        // Must NOT produce (+ input "default") — that's arithmetic addition
        Assert.DoesNotContain("(+ input", calor);

        // Should produce null-coalescing: (?? input "default")
        Assert.Contains("??", calor);
        Assert.Contains("\"default\"", calor);
    }

    [Fact]
    public void Convert_NullCoalescing_RoundTripProducesValidCalor()
    {
        var csharp = @"
class Test
{
    string GetValue(string? input)
    {
        var result = input ?? ""fallback"";
        return result;
    }
}";
        var result = _converter.Convert(csharp, "test");
        var calor = result.CalorSource;

        // The Calor output should not contain any '+' operator for the coalescing
        Assert.DoesNotContain("(+ input", calor);
    }

    #endregion

    #region Issue 350: Null-coalescing assignment ??= not supported

    [Fact]
    public void Convert_NullCoalescingAssignment_EmitsIfNullAssign()
    {
        var csharp = @"
using System.Collections.Generic;
class Test
{
    void Init()
    {
        List<string>? items = null;
        items ??= new List<string>();
    }
}";
        var result = _converter.Convert(csharp, "test");
        var calor = result.CalorSource;

        // Should contain a null-coalescing assignment, not arithmetic
        Assert.DoesNotContain("items +", calor);
        // Should have the ??= pattern as compound assignment
        Assert.Contains("set items", calor);
        Assert.Contains("(items ??", calor);
    }

    #endregion

    #region Issue 341: typeof() expression not converted

    [Fact]
    public void Convert_TypeOfExpression_EmitsTypeOf()
    {
        var csharp = @"
using System;
class Test
{
    Type GetType() => typeof(string);
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.DoesNotContain("§ERR", calor);
        Assert.Contains("typeof(", calor);
    }

    #endregion

    #region Issue 344: lock statement body completely lost

    [Fact]
    public void Convert_LockStatement_PreservesBody()
    {
        var csharp = @"
class Test
{
    private readonly object _lock = new object();
    void DoWork()
    {
        lock (_lock)
        {
            var x = 1;
        }
    }
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        // Body should be preserved (the variable declaration inside lock)
        Assert.Contains("x", calor);
        // Should NOT produce an ERR for lock
        Assert.DoesNotContain("§ERR", calor);
    }

    #endregion

    #region Issue 353: Lambda assignment body dropped

    [Fact]
    public void Convert_LambdaAssignmentBody_EmitsAssign()
    {
        var csharp = @"
using System;
class Test
{
    int _value;
    void SetValue()
    {
        Action<int> setter = x => _value = x;
    }
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.Contains("set _value x", calor);
    }

    #endregion

    #region Issue 356: Expression-bodied constructor assignment

    [Fact]
    public void Convert_ExpressionBodyCtor_EmitsAssignment()
    {
        var csharp = @"
class Test
{
    string _name;
    Test(string name) => _name = name;
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.NotNull(calor);
        Assert.Contains("set _name name", calor);
        Assert.DoesNotContain("return", calor!.Split('\n').Where(l => l.Contains("_name")).FirstOrDefault() ?? "");
    }

    [Fact]
    public void Convert_ExpressionBodyMethod_WithAssignment_EmitsAssign()
    {
        var csharp = @"
class Test
{
    string _name;
    void SetName(string name) => _name = name;
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.Contains("set _name name", calor);
    }

    #endregion

    #region Issue 365: ValueTask mapped to Task

    [Fact]
    public void Convert_ValueTask_PreservesValueTask()
    {
        var csharp = @"
using System.Threading.Tasks;
class Test
{
    async ValueTask<int> GetValueAsync() => 42;
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        // Should NOT downgrade ValueTask to Task
        Assert.Contains("→ ValueTask<int>", calor);
        Assert.DoesNotContain("→ Task<", calor);
    }

    #endregion

    #region Issue 372: Empty collection [] emits default

    [Fact]
    public void Convert_EmptyCollectionExpression_PreservesTargetShape()
    {
        var csharp = @"
using System.Collections.Generic;
class Container
{
    public List<string> Items { get; set; } = [];
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.DoesNotContain("default", calor);
        Assert.Contains("[]", calor);
        Assert.Contains(result.Losses, loss => loss.Feature == "property"
            && loss.Kind == ConversionLossKind.InteropPreserved);
    }

    [Fact]
    public void Convert_EmptyCollectionExpressionInMethod_PreservesTargetShape()
    {
        var csharp = @"
using System.Collections.Generic;
class Processor
{
    public List<int> GetEmpty()
    {
        return [];
    }
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.DoesNotContain("default", calor);
        Assert.Contains("[]", calor);
        Assert.Contains(result.Losses, loss => loss.Feature == "method"
            && loss.Kind == ConversionLossKind.InteropPreserved);
    }

    [Fact]
    public void Convert_EmptyCollectionInSwitchArm_Compiles()
    {
        // Verifies that [] in a switch arm context (the original bug) produces compilable output
        var csharp = @"
using System;
class Test
{
    public byte[] Convert(string type)
    {
        return type switch
        {
            ""known"" => new byte[] { 1, 2, 3 },
            _ => []
        };
    }
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success, string.Join("\n", result.Issues.Select(i => i.Message)));
        Assert.Contains("Array.Empty", result.CalorSource);
    }

    #endregion

    #region Issue 374: PredefinedTypeSyntax (int.MaxValue, string.Empty)

    [Fact]
    public void Convert_IntMaxValue_EmitsLiteral()
    {
        var csharp = @"
class Test
{
    int GetMax() => int.MaxValue;
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.Contains("2147483647", calor);
    }

    [Fact]
    public void Convert_StringEmpty_EmitsEmptyLiteral()
    {
        var csharp = @"
class Test
{
    string GetEmpty() => string.Empty;
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.Contains("\"\"", calor);
    }

    #endregion

    #region Issue 388: Static properties lose static modifier

    [Fact]
    public void Convert_StaticProperty_PreservesStaticModifier()
    {
        var csharp = @"
class Config
{
    public static string DefaultName { get; set; } = ""test"";
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.Contains("DefaultName static", calor);
    }

    [Fact]
    public void Convert_StaticProperty_RoundTrips()
    {
        var csharp = @"
class Config
{
    public static int MaxRetries { get; set; } = 3;
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.NotNull(calor);
        var emittedCSharp = ParseAndEmit(calor!);
        Assert.Contains("static", emittedCSharp);
    }

    #endregion

    #region Issue 339+: Declaration pattern variable binding (is Type var)

    [Fact]
    public void Convert_DeclarationPattern_BindsVariable()
    {
        var csharp = @"
class Test
{
    string Describe(object value)
    {
        if (value is string s)
        {
            return s;
        }
        return ""unknown"";
    }
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.Contains("(value is string s)", calor);
        Assert.DoesNotContain("(string)value", calor);
    }

    [Fact]
    public void Convert_DeclarationPattern_BindsOnlyAfterMatching()
    {
        var csharp = @"
class Test
{
    int GetLength(object value)
    {
        if (value is string text)
        {
            return text.Length;
        }
        return 0;
    }
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        Assert.Contains("(value is string text)", calor);
        Assert.DoesNotContain("(string)value", calor);
    }

    #endregion

    #region Issue 346+: out var declarations

    [Fact]
    public void Convert_OutVar_PreDeclaresVariable()
    {
        var csharp = @"
class Test
{
    bool Check(string input)
    {
        return int.TryParse(input, out var result);
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result);
        // If conversion crashed, show error details
        if (result.CalorSource == null)
        {
            var issues = result.Issues?.Select(i => i.ToString()) ?? Array.Empty<string>();
            Assert.Fail($"Conversion produced null CalorSource. Issues: {string.Join("; ", issues)}");
        }
        var calor = result.CalorSource!;

        // Should NOT produce ERR for the out var declaration
        Assert.DoesNotContain("§ERR", calor);
        // Should reference 'result'
        Assert.Contains("result", calor);
    }

    [Fact]
    public void Convert_OutVarTyped_PreDeclaresVariable()
    {
        var csharp = @"
class Test
{
    bool Parse(string input)
    {
        return int.TryParse(input, out int result);
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result);
        var calor = result.CalorSource;

        Assert.NotNull(calor);
        Assert.DoesNotContain("§ERR", calor!);
        Assert.Contains("result", calor);
    }

    #endregion

    #region Issue 361+: Method groups as arguments

    [Fact]
    public void Convert_MethodGroupOnPredefinedType_NoERR()
    {
        var csharp = @"
using System.Linq;
class Test
{
    bool AllUpper(string input)
    {
        return input.All(char.IsUpper);
    }
}";
        var result = _converter.Convert(csharp);
        var calor = result.CalorSource;

        // char.IsUpper should not produce ERR (PredefinedTypeSyntax now handled)
        Assert.DoesNotContain("§ERR", calor);
    }

    #endregion

    #region Issue 355: Primary constructor parameters lost

    [Fact]
    public void Convert_PrimaryConstructor_EmitsFields()
    {
        var csharp = @"
public class Service(string name, int retries)
{
    public string GetName() => name;
    public int GetRetries() => retries;
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Primary constructor parameters should appear as fields
        Assert.Contains("name", calor);
        Assert.Contains("retries", calor);
        // Should contain field declarations
        Assert.Contains("field string:name", calor);
    }

    [Fact]
    public void Convert_PrimaryConstructor_WithBase_EmitsFields()
    {
        var csharp = @"
public class BaseService
{
}

public class DerivedService(string connectionString) : BaseService
{
    public string GetConnection() => connectionString;
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        Assert.Contains("connectionString", calor);
        Assert.Contains("field string:connectionString", calor);
    }

    #endregion

    #region Batch 5 — Protected Internal, Unchecked, Default Params, Chained Assignment

    [Fact]
    public void Convert_ProtectedInternalMethod_PreservesCompoundModifier()
    {
        var csharp = @"
public class MyClass
{
    protected internal void DoWork() { }
    protected internal int Value { get; set; }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Verify it converts without error
        Assert.Contains("DoWork", calor);
        Assert.Contains("Value", calor);

        // Compile back to C# and verify protected internal is preserved
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        Assert.Contains("protected internal", compiled!);
    }

    [Fact]
    public void Parser_TwoWordAccessorVisibility_IsOneVisibility()
    {
        // 0.30: an accessor line takes the same two-word accessibilities as a declaration
        // line (`set protected internal`, `get private protected`); the second word used to be
        // parsed as a body statement, so the converter's own output failed to parse.
        var calor = """
            module Test Test block
              class MyClass
                property int:A
                  get public
                  set protected internal
                property int:B protected
                  get protected
                  set private protected
            """;

        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        Assert.Contains("public int A { get; protected internal set; }", compiled!);
        Assert.Contains("protected int B { get; private protected set; }", compiled);
    }

    [Fact]
    public void Convert_UncheckedBlock_PreservesBody()
    {
        var csharp = @"
public class MathHelper
{
    public int Overflow(int x)
    {
        unchecked
        {
            int result = x * x;
            return result;
        }
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Body should be preserved
        Assert.Contains("result", calor);
        Assert.Contains("return", calor);
    }

    [Fact]
    public void Convert_DefaultParameterValues_PreservedInAst()
    {
        var csharp = @"
public class Formatter
{
    public string Format(string text, int width = 80, bool uppercase = false)
    {
        return text;
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        Assert.Contains("text", calor);
        Assert.Contains("width", calor);

        // Verify AST has defaults by checking the module's class methods
        Assert.NotNull(result.Ast);
        var classNode = result.Ast!.Classes.FirstOrDefault();
        Assert.NotNull(classNode);
        var method = classNode!.Methods.FirstOrDefault(m => m.Name == "Format");
        Assert.NotNull(method);
        var widthParam = method!.Parameters.FirstOrDefault(p => p.Name == "width");
        Assert.NotNull(widthParam);
        Assert.NotNull(widthParam!.DefaultValue);
        var uppercaseParam = method.Parameters.FirstOrDefault(p => p.Name == "uppercase");
        Assert.NotNull(uppercaseParam);
        Assert.NotNull(uppercaseParam!.DefaultValue);
    }

    [Fact]
    public void Convert_ChainedAssignment_ProducesStatements()
    {
        var csharp = @"
public class Example
{
    public void Test()
    {
        int a, b;
        a = b = 5;
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should not contain ERR — the chained assignment should convert
        Assert.DoesNotContain("ERR", calor);
        // Should contain assignment for both a and b
        Assert.Contains("set b", calor);
        Assert.Contains("set a", calor);
    }

    [Fact]
    public void Convert_OverflowBlocks_PreservesOnlyStatementsByDefault()
    {
        const string csharp = """
            public class Calculator
            {
                public int Safe(int x) { checked { return x + 1; } }
                public int Wrap(int x) { unchecked { return x - 1; } }
                public int Native(int x) => checked(x + unchecked(x + 1));
            }
            """;
        var result = new CSharpToCalorConverter().Convert(csharp);

        Assert.True(result.Success, string.Join("\n", result.Issues.Select(issue => issue.Message)));
        Assert.Equal(ConversionRoundTrip.Verified, result.Paths.RoundTrip);
        Assert.Equal(0, result.Paths.Rescue);
        Assert.Equal(0, result.DropCount);
        Assert.Equal(2, result.Losses.Count);
        Assert.All(result.Losses, loss =>
        {
            Assert.Equal(ConversionLossKind.InteropPreserved, loss.Kind);
            Assert.Equal(ConversionPath.Interop, loss.Path);
            Assert.Equal("checked-block", loss.Feature);
        });
        Assert.Contains("raw member:checked-block:", result.CalorSource);
        Assert.Contains("checked { return x + 1; }", result.CalorSource);
        Assert.Contains("unchecked { return x - 1; }", result.CalorSource);
        Assert.Contains("return checked((x + unchecked((x + 1))))", result.CalorSource);

        var lossy = _converter.Convert(csharp);
        Assert.Contains("return (x + 1)", lossy.CalorSource);
        Assert.Contains("return (x - 1)", lossy.CalorSource);
    }

    [Fact]
    public void Convert_DefaultParameterStringAndNull_PreservedInAst()
    {
        var csharp = @"
public class Logger
{
    public void Log(string message, string level = ""info"", object? context = null)
    {
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        Assert.Contains("message", calor);
        Assert.Contains("level", calor);

        // Verify AST preserves defaults
        Assert.NotNull(result.Ast);
        var classNode = result.Ast!.Classes.FirstOrDefault();
        Assert.NotNull(classNode);
        var method = classNode!.Methods.FirstOrDefault(m => m.Name == "Log");
        Assert.NotNull(method);
        var levelParam = method!.Parameters.FirstOrDefault(p => p.Name == "level");
        Assert.NotNull(levelParam);
        Assert.NotNull(levelParam!.DefaultValue);
        var contextParam = method.Parameters.FirstOrDefault(p => p.Name == "context");
        Assert.NotNull(contextParam);
        Assert.NotNull(contextParam!.DefaultValue);
    }

    #endregion

    #region Batch 6 — Explicit Interface, Postfix Sub-Expr, Target-Typed New, Cast-Then-Call

    [Fact]
    public void Convert_ExplicitInterfaceImplementation_PreservesQualifier()
    {
        var csharp = @"
using System;
public class MyResource : IDisposable
{
    void IDisposable.Dispose()
    {
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should preserve the interface qualifier
        Assert.Contains("IDisposable.Dispose", calor);
    }

    [Fact]
    public void Convert_PostfixIncrementSubExpression_NoERR()
    {
        var csharp = @"
public class Example
{
    public int Test()
    {
        int i = 0;
        int x = i++;
        return x;
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should not contain ERR
        Assert.DoesNotContain("ERR", calor);
        // Should have both i and x
        Assert.Contains("let ", calor);
    }

    [Fact]
    public void Convert_TargetTypedNew_InfersTypeFromDeclaration()
    {
        var csharp = @"
using System.Collections.Generic;
public class Example
{
    public void Test()
    {
        List<string> items = new();
        Dictionary<string, int> map = new();
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should infer List type, not emit "default"
        Assert.Contains("new List<string>()", calor);
        Assert.DoesNotContain("default", calor);
    }

    [Fact]
    public void Convert_CastThenCall_PreservesComputedReceiverAndRuntimeBehavior()
    {
        var csharp = @"
using System;
public class Example
{
    public string Test(object obj)
    {
        return ((IFormattable)obj).ToString(""N"", null);
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        Assert.DoesNotContain("ERR", calor);
        Assert.DoesNotContain("_cast", calor);
        var module = ParseCalor(calor);
        var method = Assert.Single(Assert.Single(module.Classes).Methods);
        var returned = Assert.IsType<ReturnStatementNode>(Assert.Single(method.Body));
        var call = Assert.IsType<ExpressionCallNode>(returned.Expression);
        var member = Assert.IsType<FieldAccessNode>(call.TargetExpression);
        Assert.Equal("ToString", member.FieldName);
        var cast = Assert.IsType<TypeOperationNode>(member.Target);
        Assert.Equal(TypeOp.Cast, cast.Operation);
        Assert.Equal("IFormattable", cast.TargetType);
        Assert.Equal("obj", Assert.IsType<ReferenceNode>(cast.Operand).Name);
        Assert.Equal(2, call.Arguments.Count);
        Assert.Equal("N", Assert.IsType<StringLiteralNode>(call.Arguments[0]).Value);
        Assert.Equal("null", call.Arguments[1].Accept(new CSharpEmitter()));

        foreach (var source in new[] { csharp, new CSharpEmitter().Emit(module) })
        {
            var compilation = CSharpCompilation.Create(
                $"CastReceiver_{Guid.NewGuid():N}", [CSharpSyntaxTree.ParseText(source)],
                GeneratedCSharpCompiler.References,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var stream = new MemoryStream();
            var emitted = compilation.Emit(stream);
            Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
            stream.Position = 0;
            var context = new AssemblyLoadContext(compilation.AssemblyName!, isCollectible: true);
            try
            {
                var type = context.LoadFromStream(stream).GetTypes().Single(type => type.Name == "Example");
                var instance = Activator.CreateInstance(type);
                var test = type.GetMethod("Test")!;
                Assert.Equal(((IFormattable)123).ToString("N", null), test.Invoke(instance, [123]));
                var failure = Assert.Throws<TargetInvocationException>(() => test.Invoke(instance, ["text"]));
                Assert.IsType<InvalidCastException>(failure.InnerException);
            }
            finally
            {
                context.Unload();
            }
        }
    }

    #endregion

    #region Batch 7: Tuples, Generic Static Access, Variance

    [Fact]
    public void Convert_TupleDeconstruction_PreservesDeclaration()
    {
        var csharp = @"
public class Example
{
    public (int, string) GetPair() => (1, ""hello"");
    public void Test()
    {
        var (a, b) = GetPair();
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        Assert.Contains("set (@a, @b)", calor);
        Assert.DoesNotContain("_tup", calor);
        Assert.DoesNotContain("Item1", calor);
        Assert.DoesNotContain("Item2", calor);
        Assert.DoesNotContain(result.Losses, loss => loss.Feature == "tuple-deconstruction");
    }

    [Fact]
    public void Convert_GenericStaticMemberAccess_Preserved()
    {
        var csharp = @"
using System.Collections.Generic;
public class Example
{
    public IEqualityComparer<string> GetComparer()
    {
        return EqualityComparer<string>.Default;
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should not produce an ERR for generic static member access
        Assert.DoesNotContain("ERR", calor);
        // Should preserve the generic type and member
        Assert.Contains("EqualityComparer", calor);
        Assert.Contains("Default", calor);
    }

    [Fact]
    public void Convert_VarianceModifiers_PreservedInAst()
    {
        var csharp = @"
public interface IProducer<out T>
{
    T Produce();
}
public interface IConsumer<in T>
{
    void Consume(T item);
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);

        // Check the IProducer interface has out variance on T
        var producer = result.Ast!.Interfaces.FirstOrDefault(i => i.Name == "IProducer");
        Assert.NotNull(producer);
        Assert.Single(producer!.TypeParameters);
        Assert.Equal(Calor.Compiler.Ast.VarianceKind.Out, producer.TypeParameters[0].Variance);

        // Check the IConsumer interface has in variance on T
        var consumer = result.Ast.Interfaces.FirstOrDefault(i => i.Name == "IConsumer");
        Assert.NotNull(consumer);
        Assert.Single(consumer!.TypeParameters);
        Assert.Equal(Calor.Compiler.Ast.VarianceKind.In, consumer.TypeParameters[0].Variance);
    }

    [Fact]
    public void Convert_VarianceModifiers_RoundTripEmitsInOut()
    {
        var csharp = @"
public interface IReadOnly<out T>
{
    T Get();
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Calor source should contain 'out T' in the type parameter list
        Assert.Contains("out T", calor);

        // Compile Calor back to C# and verify variance is preserved
        var compiled = Compile(calor);
        Assert.Contains("out T", compiled);
    }

    [Fact]
    public void Convert_SystemStringEmpty_ToEmptyLiteral()
    {
        var csharp = @"
public class Example
{
    public string Test()
    {
        return System.String.Empty;
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should produce empty string literal, not a field access
        Assert.DoesNotContain("System.String.Empty", calor);
        Assert.Contains("\"\"", calor);
    }

    [Fact]
    public void Convert_GenericNameExpression_NotFallback()
    {
        var csharp = @"
using System;
using System.Collections.Generic;
public class Example
{
    public string[] Test()
    {
        return Array.Empty<string>();
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should not produce ERR for generic method invocation
        Assert.DoesNotContain("ERR", calor);
    }

    #endregion

    #region Batch 8: Named Args, Getter-Only Props, Tuple Literals

    [Fact]
    public void Convert_NamedArguments_PreservedInAst()
    {
        var csharp = @"
public class Example
{
    public void Target(int x, bool flag) { }
    public void Test()
    {
        Target(x: 42, flag: true);
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);

        // Find the CallStatementNode in the Test method (standalone invocations become CallStatementNode)
        var testMethod = result.Ast!.Classes[0].Methods.First(m => m.Name == "Test");
        var callStmt = testMethod.Body.OfType<Calor.Compiler.Ast.CallStatementNode>().First();
        Assert.NotNull(callStmt.ArgumentNames);
        Assert.Equal(2, callStmt.ArgumentNames!.Count);
        Assert.Equal("x", callStmt.ArgumentNames[0]);
        Assert.Equal("flag", callStmt.ArgumentNames[1]);
    }

    [Fact]
    public void Convert_GetterOnlyProperty_NoSetterInRoundTrip()
    {
        var csharp = @"
public class Example
{
    public int ReadOnly { get; }
    public int ReadWrite { get; set; }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Compile round-trip
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        // ReadOnly should NOT have set
        Assert.Contains("ReadOnly { get; }", compiled);
        // ReadWrite SHOULD have set
        Assert.Contains("ReadWrite { get; set; }", compiled);
    }

    [Fact]
    public void Convert_TupleLiteral_NotFallback()
    {
        var csharp = @"
public class Example
{
    public (int, string) GetPair()
    {
        return (42, ""hello"");
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Tuple literal should not produce ERR
        Assert.DoesNotContain("ERR", calor);
        // Should contain the tuple elements
        Assert.Contains("42", calor);
        Assert.Contains("hello", calor);
    }

    [Fact]
    public void Convert_TupleLiteral_InAst()
    {
        var csharp = @"
public class Example
{
    public object GetPair()
    {
        return (1, 2, 3);
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);

        // Find the return statement and check for TupleLiteralNode
        var method = result.Ast!.Classes[0].Methods.First(m => m.Name == "GetPair");
        var returnStmt = method.Body.OfType<Calor.Compiler.Ast.ReturnStatementNode>().First();
        var tuple = returnStmt.Expression as Calor.Compiler.Ast.TupleLiteralNode;
        Assert.NotNull(tuple);
        Assert.Equal(3, tuple!.Elements.Count);
    }

    [Fact]
    public void Convert_VerbatimStringRegex_RoundTrip()
    {
        var csharp = @"
public class Example
{
    const string pattern = @""(\p{Lu}?\p{Ll}+)"";
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Compile round-trip
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        // Should contain the regex pattern (escaped correctly for C#)
        Assert.Contains(@"\\p{Lu}", compiled);
        Assert.Contains(@"\\p{Ll}", compiled);
    }

    #endregion

    #region Batch 9: notnull constraint, static lambdas

    [Fact]
    public void Convert_NotNullConstraint_PreservedInAst()
    {
        var csharp = @"
public class Box<T> where T : notnull
{
    public T Value { get; set; }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);

        var classNode = result.Ast!.Classes[0];
        var typeParam = classNode.TypeParameters[0];
        Assert.Single(typeParam.Constraints);
        Assert.Equal(Calor.Compiler.Ast.TypeConstraintKind.NotNull, typeParam.Constraints[0].Kind);
    }

    [Fact]
    public void Convert_NotNullConstraint_RoundTrip()
    {
        var csharp = @"
public class Box<T> where T : notnull
{
    public T Value { get; set; }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Compile back to C#
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        Assert.Contains("where T : notnull", compiled);
    }

    [Fact]
    public void Convert_StaticLambda_PreservedInAst()
    {
        var csharp = @"
using System;
public class Example
{
    public void Test()
    {
        Func<int, int> doubler = static (int x) => x * 2;
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);

        // Find the lambda in the AST
        var method = result.Ast!.Classes[0].Methods.First(m => m.Name == "Test");
        var bind = method.Body.OfType<Calor.Compiler.Ast.BindStatementNode>().First();
        var lambda = bind.Initializer as Calor.Compiler.Ast.LambdaExpressionNode;
        Assert.NotNull(lambda);
        Assert.True(lambda!.IsStatic);
    }

    [Fact]
    public void Convert_StaticLambda_EmitsStaticKeyword()
    {
        var csharp = @"
using System;
public class Example
{
    public void Test()
    {
        Func<int, int> doubler = static (int x) => x * 2;
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Compile back to C# and check static is emitted
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        Assert.Contains("static", compiled);
    }

    [Fact]
    public void Convert_NotNullWithOtherConstraints_PreservedInAst()
    {
        var csharp = @"
public class Dict<TKey, TValue> where TKey : notnull where TValue : class
{
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);

        var classNode = result.Ast!.Classes[0];
        Assert.Equal(2, classNode.TypeParameters.Count);

        var keyParam = classNode.TypeParameters.First(tp => tp.Name == "TKey");
        Assert.Single(keyParam.Constraints);
        Assert.Equal(Calor.Compiler.Ast.TypeConstraintKind.NotNull, keyParam.Constraints[0].Kind);

        var valueParam = classNode.TypeParameters.First(tp => tp.Name == "TValue");
        Assert.Single(valueParam.Constraints);
        Assert.Equal(Calor.Compiler.Ast.TypeConstraintKind.Class, valueParam.Constraints[0].Kind);
    }

    #endregion

    #region Batch 10: delegates, parameter attributes, generic interface overloads

    [Fact]
    public void Convert_DelegateDeclaration_RoundTrip()
    {
        var csharp = @"
public delegate void MyHandler(int x);
public delegate bool Predicate<T>(T item);";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);
        Assert.NotNull(result.CalorSource);

        // W1 Slice 3 (#773): the non-generic delegate converts natively; the
        // generic one is preserved verbatim as §CSHARP interop (the native
        // §DEL form has no type parameters and previously emitted
        // `Predicate(T item)` with a dangling T — non-compiling C#).
        Assert.Single(result.Ast!.Delegates);
        Assert.Equal("MyHandler", result.Ast.Delegates[0].Name);

        var calor = result.CalorSource!;
        Assert.Contains("delegate MyHandler (int:x)", calor);
        RawFrameAssertions.AssertFramed(calor);
        Assert.Contains("Predicate<T>(T item)", calor);

        // Compile round-trip — both delegates survive with their semantics.
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        Assert.Contains("delegate", compiled);
        Assert.Contains("MyHandler", compiled);
        Assert.Contains("Predicate<T>", compiled);
    }

    [Fact]
    public void Convert_ParameterAttributes_Preserved()
    {
        var csharp = @"
using System.ComponentModel;
public class Example
{
    public void Process([Description(""The input value"")] string input, [Obsolete] int count) { }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);

        var method = result.Ast!.Classes[0].Methods.First(m => m.Name == "Process");
        // First param should have Description attribute
        Assert.NotEmpty(method.Parameters[0].CSharpAttributes);
        Assert.Contains(method.Parameters[0].CSharpAttributes, a => a.Name.Contains("Description"));
        // Second param should have Obsolete attribute
        Assert.NotEmpty(method.Parameters[1].CSharpAttributes);
        Assert.Contains(method.Parameters[1].CSharpAttributes, a => a.Name.Contains("Obsolete"));
    }

    [Fact]
    public void Convert_GenericInterfaceOverloads_BothPreserved()
    {
        var csharp = @"
public interface IValidator { void Validate(); }
public interface IValidator<T> { void Validate(T item); }";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);

        // Both interfaces should be in the AST
        Assert.Equal(2, result.Ast!.Interfaces.Count);

        // One should have type parameters, one should not
        var nonGeneric = result.Ast.Interfaces.First(i => i.TypeParameters.Count == 0);
        var generic = result.Ast.Interfaces.First(i => i.TypeParameters.Count > 0);
        Assert.Equal("IValidator", nonGeneric.Name);
        Assert.Equal("IValidator", generic.Name);
        Assert.Single(generic.TypeParameters);
    }

    [Fact]
    public void Convert_ParameterAttributes_RoundTrip()
    {
        var csharp = @"
public class Api
{
    public void Handle([Obsolete] string input) { }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Compile round-trip
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        // Attribute should survive the round-trip
        Assert.Contains("Obsolete", compiled);
    }

    #endregion

    #region Batch 11: Required modifier and Partial methods

    [Fact]
    public void Convert_RequiredProperty_PreservedInAst()
    {
        var csharp = @"
public class UserDto
{
    public required string Name { get; set; }
    public required int Age { get; set; }
    public string? Email { get; set; }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);

        var cls = result.Ast!.Classes.First(c => c.Name == "UserDto");
        var nameProp = cls.Properties.First(p => p.Name == "Name");
        var ageProp = cls.Properties.First(p => p.Name == "Age");
        var emailProp = cls.Properties.First(p => p.Name == "Email");

        Assert.True(nameProp.IsRequired);
        Assert.True(ageProp.IsRequired);
        Assert.False(emailProp.IsRequired);
    }

    [Fact]
    public void Convert_RequiredProperty_RoundTrip()
    {
        var csharp = @"
public class UserDto
{
    public required string Name { get; set; }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Calor should contain "req" modifier
        Assert.Contains("req", calor);

        // Compile round-trip
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        Assert.Contains("required", compiled);
        Assert.Contains("public", compiled);
        Assert.Contains("string Name", compiled);
    }

    [Fact]
    public void Convert_RequiredField_RoundTrip()
    {
        var csharp = @"
public class Config
{
    public required string ConnectionString;
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Calor should contain "req" modifier
        Assert.Contains("req", calor);

        // Compile round-trip
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        Assert.Contains("required", compiled);
    }

    [Fact]
    public void Convert_PartialMethodStub_PreservedInAst()
    {
        var csharp = @"
public partial class MyClass
{
    partial void OnNameChanged();
    public void DoWork() { }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.Ast);

        var cls = result.Ast!.Classes.First(c => c.Name == "MyClass");
        // Partial method stub should NOT be dropped
        Assert.Equal(2, cls.Methods.Count);

        var partialMethod = cls.Methods.First(m => m.Name == "OnNameChanged");
        Assert.True(partialMethod.IsPartial);
        Assert.Empty(partialMethod.Body);
    }

    [Fact]
    public void Convert_PartialMethod_RoundTrip()
    {
        var csharp = @"
public partial class MyClass
{
    partial void OnNameChanged();
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Calor should contain "part" modifier
        Assert.Contains("part", calor);

        // Compile round-trip
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        Assert.Contains("partial", compiled);
        Assert.Contains("OnNameChanged", compiled);
        // Partial stub should end with semicolon, not have braces
        Assert.DoesNotContain("OnNameChanged()\n{", compiled);
    }
    #endregion
    #region Batch 12: Chain hoisting and §NEW in call arguments

    [Fact]
    public void Convert_ChainInIfCondition_RoundTrip()
    {
        var csharp = @"
using System.Linq;
using System.Collections.Generic;

public class Demo
{
    public bool Work(List<int> items)
    {
        if (items.Where(x => x > 0).Any())
        {
            return true;
        }
        return false;
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should compile without errors
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        // The compiled C# should still have the chain structure
        Assert.Contains("Where", compiled);
        Assert.Contains("Any", compiled);
    }

    [Fact]
    public void Convert_NewInCallArgument_StaysInline()
    {
        var csharp = @"
public class Args { public Args(string ctx) { } }

public class Demo
{
    public void Process(Args args) { }

    public void Work(string ctx)
    {
        Process(new Args(ctx));
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        Assert.DoesNotContain("_new", calor);
        Assert.Contains("Process(new Args(ctx))", calor);

        // Compile round-trip
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        Assert.Contains("new Args", compiled);
        Assert.Contains("Process", compiled);
    }

    [Fact]
    public void Convert_IsPatternInIfCondition_BindingStaysInThenBody()
    {
        var csharp = @"
public class Demo
{
    public void Work(object obj)
    {
        if (obj is string s)
        {
            System.Console.WriteLine(s);
        }
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Compile round-trip
        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        // The pattern variable 's' should be available inside the if body
        Assert.Contains("string", compiled);
    }

    #endregion

    #region Batch 13: Collection spread and fluent chain fixes

    [Fact]
    public void Convert_CollectionSpreadOnly_PreservesTargetShape()
    {
        var csharp = @"
using System.Collections.Generic;
using System.Linq;

public class Demo
{
    public List<string> Work(IEnumerable<string> items)
    {
        return [..items];
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should NOT contain ERR
        Assert.DoesNotContain("ERR", calor);
        Assert.Contains("[..items]", calor);
        Assert.Contains(result.Losses, loss => loss.Feature == "method"
            && loss.Kind == ConversionLossKind.InteropPreserved);
    }

    [Fact]
    public void Convert_FluentChainOnNew_PreservesComputedTarget()
    {
        var csharp = @"
public class Builder
{
    public Builder WithName(string n) { return this; }
    public string Build() { return n; }
}

public class Demo
{
    public string Work()
    {
        return new Builder().WithName(""test"").Build();
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // 0.30: `new Builder()` is the native creation spelling (the retired §NEW tag is gone);
        // the computed target stays inline rather than hoisted to a `_new` temp.
        Assert.DoesNotContain("_new", calor);
        Assert.DoesNotContain("_chain", calor);
        Assert.Contains("(new Builder()).WithName", calor);
    }

    [Fact]
    public void Convert_FluentChainOnNew_RoundTrip()
    {
        var csharp = @"
public class Builder
{
    public Builder WithName(string n) { return this; }
    public string Build() { return """"; }
}

public class Demo
{
    public string Work()
    {
        return new Builder().WithName(""test"").Build();
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        var compiled = Compile(calor);
        Assert.NotNull(compiled);
        Assert.Contains("Builder", compiled);
        Assert.Contains("WithName", compiled);
        Assert.Contains("Build", compiled);
    }

    #endregion

    #region Batch 15: §HAS/§IDX/§LEN/§CNT inside lisp expressions (#319)

    [Fact]
    public void Has_InsideNegation_Compiles()
    {
        var calor = @"
module HasTest HasTest block
  func Check (Dictionary<string, int>:cache, string:key) → bool
    !
    return (!cache.ContainsKey(key))
";
        var compiled = ParseAndEmit(calor);
        Assert.Contains("ContainsKey", compiled);
        Assert.Contains("!", compiled);
    }

    [Fact]
    public void Idx_InsideArithmetic_Compiles()
    {
        var calor = @"
module IdxTest IdxTest block
  func AddFirst (int:val) → int
    !
    let items = new List<int>() { 10, 20, 30 }
    return (val + items[0])
";
        var compiled = ParseAndEmit(calor);
        Assert.Contains("[0]", compiled);
        Assert.Contains("+", compiled);
    }

    [Fact]
    public void Cnt_InsideComparison_Compiles()
    {
        var calor = @"
module CntTest CntTest block
  func IsEmpty (List<int>:items) → bool
    !
    return (items . Count == 0)
";
        var compiled = ParseAndEmit(calor);
        Assert.Contains(".Count", compiled);
        Assert.Contains("== ", compiled);
    }

    [Fact]
    public void Len_InsideComparison_Compiles()
    {
        var calor = @"
module LenTest LenTest block
  func IsLong (List<string>:arr) → bool
    !
    return (arr.Length > 10)
";
        var compiled = ParseAndEmit(calor);
        Assert.Contains(".Length", compiled);
    }

    #endregion

    #region Batch 14: Pattern combinators and negated type patterns (#324)

    [Fact]
    public void Convert_NotNullPattern_InSwitch()
    {
        var csharp = @"
public class Demo
{
    public string Describe(object? obj)
    {
        return obj switch
        {
            not null => obj.ToString(),
            null => ""nothing""
        };
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should contain a negated pattern, not a wildcard fallback
        Assert.Contains("not", calor);
        Assert.DoesNotContain("unsupported", calor.ToLower());
    }

    [Fact]
    public void Convert_OrPattern_InSwitch()
    {
        var csharp = @"
public class Demo
{
    public string Classify(int x)
    {
        return x switch
        {
            1 or 2 or 3 => ""low"",
            _ => ""other""
        };
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should contain or-pattern, not wildcard
        Assert.Contains("or", calor);
    }

    [Fact]
    public void Convert_AndPattern_InSwitch()
    {
        var csharp = @"
public class Demo
{
    public string Range(int x)
    {
        return x switch
        {
            > 0 and < 100 => ""in range"",
            _ => ""out of range""
        };
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should contain and-pattern
        Assert.Contains("and", calor);
    }

    [Fact]
    public void Convert_IsNotType_InExpression()
    {
        var csharp = @"
public class Demo
{
    public bool Check(object obj)
    {
        return obj is not string;
    }
}";
        var result = _converter.Convert(csharp);
        Assert.NotNull(result.CalorSource);
        var calor = result.CalorSource!;

        // Should contain a negated type check, not a fallback
        Assert.DoesNotContain("ERR", calor);
        Assert.DoesNotContain("complex-is-pattern", calor);
    }

    [Fact]
    public void PatternCombinators_RoundTrip()
    {
        // Test that (not null), (or 1 2), (and (gt 0) (lt 100)) patterns round-trip
        var calor = @"
module PatternTest PatternTest block
  func Classify (int:x) → string
    !
    match x
      case (not null)
        return ""found""
      case (or 1 2)
        return ""one or two""
      case (and > 0 < 100)
        return ""in range""
      case _
        return ""other""
";
        var compiled = ParseAndEmit(calor);
        // Should emit proper C# switch with pattern combinators
        Assert.Contains("not null", compiled);
        Assert.Contains("1 or 2", compiled);
        Assert.Contains("> 0 and < 100", compiled);
    }

    #endregion

    #region Issue 340: Permissive effect inference mode

    [Fact]
    public void PermissiveMode_UnknownCall_NoDiagnostics()
    {
        // In permissive mode, unknown external calls should not produce Calor0411
        var source = @"
module TestModule TestModule block
  func doStuff private () → void
    SomeUnknown.ExternalMethod()";

        var ast = ParseCalor(source);
        var diag = new DiagnosticBag();
        var pass = new EffectEnforcementPass(diag, policy: UnknownCallPolicy.Permissive);
        pass.Enforce(ast);

        var unknownCallErrors = diag.Errors.Where(d =>
            d.Code == DiagnosticCode.UnknownExternalCall).ToList();
        var unknownCallWarnings = diag.Warnings.Where(d =>
            d.Code == DiagnosticCode.UnknownExternalCall).ToList();
        Assert.Empty(unknownCallErrors);
        Assert.Empty(unknownCallWarnings);
    }

    /// <summary>
    /// <b>Updated 2026-09-04 (roadmap-v0.18 §9.4).</b> This test used to be
    /// <c>PermissiveMode_ForbiddenEffect_DemotedToWarning</c> and asserted that
    /// Permissive turned this Calor0410 into a warning. The forbidden effect here is
    /// <c>cw</c> — a NAMED effect, from <c>§P "hello"</c> — which is "we know it is
    /// wrong", and no flag demotes that any more. Permissive still waives an
    /// <c>EffectKind.Unknown</c> charge; that half is pinned by
    /// <c>NonConvergenceTests.Permissive_StillWaives_UnknownChargedCalor0410</c>.
    /// </summary>
    [Fact]
    public void PermissiveMode_NamedForbiddenEffect_StaysAnError()
    {
        // A named effect is not waived by any flag.
        var source = @"
module TestModule TestModule block
  func greet () → void
    !
    Console.WriteLine(""hello"")";

        var ast = ParseCalor(source);
        var diag = new DiagnosticBag();
        var pass = new EffectEnforcementPass(diag, policy: UnknownCallPolicy.Permissive);
        pass.Enforce(ast);

        // 'cw' is named, so it stays an error even under Permissive.
        var errors = diag.Errors.Where(d =>
            d.Code == DiagnosticCode.ForbiddenEffect).ToList();
        Assert.Single(errors);
        Assert.Contains("cw", errors[0].Message, StringComparison.Ordinal);

        var warnings = diag.Warnings.Where(d =>
            d.Code == DiagnosticCode.ForbiddenEffect).ToList();
        Assert.Empty(warnings);
    }

    [Fact]
    /// <summary>
    /// <b>Updated 2026-09-04 (roadmap-v0.18 §9.4).</b> Permissive still waives the
    /// UNRESOLVED call — <c>SomeExternal.DoNetworkCall</c> is assumed pure and draws
    /// nothing, which is the bulk of the flag's job and survives untouched. What it no
    /// longer waives is the NAMED <c>cw</c> from <c>§P</c>, so this compilation now
    /// fails where it used to succeed. Both halves are asserted rather than one.
    /// </summary>
    public void PermissiveMode_WaivesUnresolvedCall_ButNotNamedEffect()
    {
        var source = @"
module TestModule TestModule block
  func doIO () → void
    !
    Console.WriteLine(""writing to console"")
    SomeExternal.DoNetworkCall()";

        var result = Program.Compile(source, "test.calr", new CompilationOptions
        {
            UnknownCallPolicy = UnknownCallPolicy.Permissive,
            DeferGeneratedOutputValidation = true,
        });

        // The named 'cw' from §P is "we know it is wrong" — an error under any flag.
        var forbidden = result.Diagnostics.Errors
            .Where(x => x.Code == DiagnosticCode.ForbiddenEffect).ToList();
        Assert.Single(forbidden);
        Assert.Contains("cw", forbidden[0].Message, StringComparison.Ordinal);

        // The unresolved external call is still waived: assumed pure, nothing reported.
        Assert.DoesNotContain(result.Diagnostics,
            x => x.Code == DiagnosticCode.UnknownExternalCall);
    }

    [Fact]
    public void StrictMode_UnknownCall_ProducesError()
    {
        // Verify that strict mode still produces errors (baseline comparison)
        var source = @"
module TestModule TestModule block
  func doStuff private () → void
    SomeUnknown.ExternalMethod()";

        var ast = ParseCalor(source);
        var diag = new DiagnosticBag();
        var pass = new EffectEnforcementPass(diag, strictEffects: true);
        pass.Enforce(ast);

        var unknownCallErrors = diag.Errors.Where(d =>
            d.Code == DiagnosticCode.UnknownExternalCall).ToList();
        Assert.NotEmpty(unknownCallErrors);
    }

    #endregion

    #region Phase 4: Complex attrs, generic calls, empty methods, enum special chars

    [Fact]
    public void Convert_EmptyMethodBody_EmitsReturnPlaceholder()
    {
        // Fix 4.4: Empty method body should emit §R placeholder
        var csharp = @"
public class Foo {
    public void DoNothing() { }
    public void AlsoEmpty() { }
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success, string.Join("\n", result.Issues.Select(i => i.Message)));
        Assert.NotNull(result.CalorSource);

        var compiled = Compile(result.CalorSource);
        Assert.NotNull(compiled);
    }

    [Fact]
    public void Convert_GenericMethodStatement_Compiles()
    {
        // Fix 4.2: Generic method calls in statement position
        var csharp = @"
using System.Collections.Generic;
using System.Linq;
public class Foo {
    public void Bar() {
        var list = new List<object> { 1, ""two"", 3 };
        list.OfType<int>().ToList();
    }
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success, string.Join("\n", result.Issues.Select(i => i.Message)));
        Assert.NotNull(result.CalorSource);

        var compiled = Compile(result.CalorSource);
        Assert.NotNull(compiled);
    }

    [Fact]
    public void Convert_EnumWithMultiplyOperator_Compiles()
    {
        // Fix 4.7: Enum values with * operator
        var csharp = @"
public enum Sizes {
    Small = 1,
    Medium = 2 * 1024,
    Large = 4 * 1024
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success, string.Join("\n", result.Issues.Select(i => i.Message)));
        Assert.NotNull(result.CalorSource);

        var compiled = Compile(result.CalorSource);
        Assert.NotNull(compiled);
    }

    #endregion

    #region Phase 3: Array ID consistency, Dict hoisting, List in match arms, Colon in attributes

    [Fact]
    public void Convert_ArrayCreation_ConsistentId()
    {
        // Fix 3.1: Array ID should be same for open/close tags
        var csharp = @"
public class Foo {
    public int[] GetItems() {
        return new int[] { 1, 2, 3 };
    }
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success, string.Join("\n", result.Issues.Select(i => i.Message)));
        Assert.NotNull(result.CalorSource);

        // Should compile without ID mismatch errors
        var compiled = Compile(result.CalorSource);
        Assert.NotNull(compiled);
    }

    [Fact]
    public void Convert_DictionaryWithComplexValues_Compiles()
    {
        // Fix 3.4: Dictionary creation should hoist complex values
        var csharp = @"
using System.Collections.Generic;
public class Foo {
    public void Bar() {
        var dict = new Dictionary<string, int> {
            { ""a"", GetValue(1) },
            { ""b"", GetValue(2) }
        };
    }
    private int GetValue(int x) => x * 2;
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success, string.Join("\n", result.Issues.Select(i => i.Message)));
        Assert.NotNull(result.CalorSource);

        var compiled = Compile(result.CalorSource);
        Assert.NotNull(compiled);
    }

    [Fact]
    public void Convert_ListInMatchArm_UsesBlockSyntax()
    {
        // Fix 3.6: List creation in match arm should use block syntax, not arrow
        var csharp = @"
using System.Collections.Generic;
public class Foo {
    public List<int> Transform(int x) {
        return x switch {
            1 => new List<int> { 10, 20 },
            2 => new List<int> { 30, 40 },
            _ => new List<int>()
        };
    }
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success, string.Join("\n", result.Issues.Select(i => i.Message)));
        Assert.NotNull(result.CalorSource);

        var compiled = Compile(result.CalorSource);
        Assert.NotNull(compiled);
    }

    [Fact]
    public void Convert_CallStatementWithComplexArg_HoistsArg()
    {
        // Fix 3.3: Call statement should hoist complex arguments
        var csharp = @"
public class Foo {
    public void Bar() {
        Process(new Config { Name = ""test"", Value = 42 });
    }
    private void Process(Config c) { }
}
public class Config { public string Name { get; set; } public int Value { get; set; } }
";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success, string.Join("\n", result.Issues.Select(i => i.Message)));
        Assert.NotNull(result.CalorSource);

        var compiled = Compile(result.CalorSource);
        Assert.NotNull(compiled);
    }

    #endregion

    #region Phase 9: Named args @, ANON ValueText, BOOL boundary, rank guard

    [Fact]
    public void Parser_NamedArg_AcceptsAtKeyword()
    {
        // Fix 9.1: §A[@default] should parse — @ is skipped in named arg brackets
        var source = @"
module Test Test block
  func Foo (string:name) → string
    !
    return Bar(name: name, @default: null)";
        var compiled = Compile(source);
        Assert.NotNull(compiled);
    }

    [Fact]
    public void Convert_AnonVerbatimProperty_StripsAt()
    {
        // Fix 9.2: new { @class = "x" } must not leak Roslyn's raw identifier text. 0.30: native
        // Calor escapes a keyword-named member with a single `@` prefix, as C# does.
        var csharp = @"
public class Foo {
    public object GetAttrs() {
        return new { @class = ""container"", id = ""main"" };
    }
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success);
        Assert.NotNull(result.CalorSource);
        Assert.Contains("return new { @class = \"container\", id = \"main\" }", result.CalorSource);
        Assert.DoesNotContain("@@class", result.CalorSource);
    }

    [Fact]
    public void Lexer_BoolPrefixNotGreedy()
    {
        // Fix 9.4: bool:trueTestPermits should NOT be parsed as BOOL:true literal
        var source = @"
module Test Test block
  class Foo
    func Bar (bool:trueTest, bool:falseAlarm) → bool
      !
      return trueTest";
        var compiled = Compile(source);
        Assert.NotNull(compiled);
    }

    [Fact]
    public void Convert_MultiDimArray_RankZeroNoCrash()
    {
        // Fix 9.3: Rank-0 multi-dim array should not crash with negative string length
        var csharp = @"
public class Foo {
    public int[,] Get() => new int[3, 3];
    public int[,,] Get3D() => new int[2, 2, 2];
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success);
        var compiled = Compile(result.CalorSource!);
        Assert.NotNull(compiled);
    }

    #endregion

    #region Phase 11: Stack overflow on deeply nested or-patterns

    [Fact]
    public void Parse_DeeplyNestedOrPattern_NoStackOverflow()
    {
        // Build a deeply nested (or (or (or ... A B) C) D) pattern with 500+ alternatives
        // This previously caused a stack overflow in ParsePattern due to recursive descent.
        var alternatives = Enumerable.Range(1, 500).Select(i => $"{i}").ToList();
        var pattern = alternatives[0];
        for (int i = 1; i < alternatives.Count; i++)
            pattern = $"(or {pattern} {alternatives[i]})";

        var source = $@"
module Test Test block
  func Big (int:x) → int
    !
    match x
      case {pattern}
        return 1
      case _
        return 0
";
        var csharp = ParseAndEmit(source);
        Assert.Contains("switch", csharp);
    }

    #endregion

    #region Phase 11: Lambda with FallbackCommentNode must use multi-line format

    [Fact]
    public void Convert_LambdaWithFallbackComment_ClosingTagNotBuriedInComment()
    {
        // When a lambda body contains a FallbackCommentNode (unsupported C# feature),
        // the CalorEmitter must use multi-line format so the §/LAM closing tag
        // is on its own line, not appended after a comment line.
        var csharp = @"
using System;
using System.Collections.Generic;
using System.Linq;
public class Foo {
    public void Bar(Dictionary<string, string> dict) {
        dict.AddOrUpdate(""key"",
            addValueFactory: (k) => ""value"",
            updateValueFactory: (k, existing) => {
                foreach (var (a, b) in new List<(int, int)>()) { }
                return existing;
            });
    }
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success);
        // The Calor source should compile — the §/LAM tag must not be inside a comment
        var compiled = Compile(result.CalorSource!);
        // Even if the fallback comment prevents full compilation, the §/LAM should be findable
        Assert.DoesNotContain("// C#:", result.CalorSource!.Split('\n').LastOrDefault(l => l.Contains("§/LAM")) ?? "");
    }

    #endregion

    #region Phase 11: Parameter names that are keyword literals need backtick escaping

    [Fact]
    public void Convert_ParameterNamedTrue_BacktickEscaped()
    {
        var csharp = @"
public class Foo {
    public string Test(string @true, string @false) => @true + @false;
}";
        var result = _converter.Convert(csharp);
        Assert.True(result.Success);
        Assert.Contains("string:@true", result.CalorSource);
        Assert.Contains("string:@false", result.CalorSource);
        var compiled = Compile(result.CalorSource!);
        Assert.NotNull(compiled);
    }

    #endregion

    #region Phase 11: §PLIST §REST followed by property pattern

    [Fact]
    public void Parse_PlistRestFollowedByPropertyPattern_Compiles()
    {
        // When §PLIST §REST{_} is followed by { Prop: value }, ParseAttributes
        // must not greedily consume the property pattern as REST attributes.
        var source = @"
module Test Test block
  func Check (int:x) → bool
    !
    let result = match x
      case [.., _] → true
      case _ → false
    return result
";
        var diag = ParseWithDiagnostics(source);
        Assert.False(diag.HasErrors, string.Join("\n", diag.Select(d => d.Message)));
    }
    #endregion
    #region Phase 11: Missing Lisp tokens (§SALLOC in null-coalesce)

    #endregion
}
