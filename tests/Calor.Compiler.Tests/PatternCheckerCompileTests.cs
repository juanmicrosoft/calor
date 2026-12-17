using Calor.Compiler.Analysis;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// The pattern checker as <see cref="Program.Compile(string, string?, bool)"/> runs it: with the
/// type checker's match target types, over every match in the module.
/// </summary>
public class PatternCheckerCompileTests
{
    private const string SignalEnum = """
        module M
          enum Signal
            Red
            Amber
            Green

        """;

    private static IReadOnlyList<Diagnostic> Compile(string source, CompilationOptions? options = null)
    {
        var result = Program.Compile(source, "test.calr", options ?? new CompilationOptions());
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics.Select(d => $"{d.Code} {d.Message}")));
        Assert.NotEmpty(result.GeneratedCode);
        return result.Diagnostics.ToList();
    }

    private static IEnumerable<Diagnostic> PatternDiagnostics(IEnumerable<Diagnostic> diagnostics)
        => diagnostics.Where(d => d.Code is DiagnosticCode.NonExhaustiveMatch
            or DiagnosticCode.UnreachablePattern or DiagnosticCode.DuplicatePattern);

    private static string InFunction(string body)
        => "module M\n  func Gate public (bool:open) → string\n    !\n"
            + string.Join("\n", body.Split('\n').Select(line => "    " + line));

    // Defects 1 and 2: the checker had no type for a variable target, and never saw a match
    // outside a statement-position match in a module function.

    [Theory]
    [InlineData("return match open\n  case true → \"open\"")]
    [InlineData("let string:label = match open\n  case true → \"open\"\nreturn label")]
    [InlineData("let bool:copy = open\nreturn match copy\n  case true → \"open\"")]
    [InlineData("let string:label = \"gate \" + match open\n  case true → \"open\"\nreturn label")]
    [InlineData("return match open\n  case true → \"open\"\n  case false → match open\n    case true → \"shut\"")]
    [InlineData("let System.Func<bool, string>:describe = (bool:flag) =>\n  return match flag\n    case true → \"open\"\nreturn describe(open) ?? \"\"")]
    [InlineData("match open\n  case true\n    return \"open\"\nreturn \"shut\"")]
    [InlineData("try\n  return match open\n    case true → \"open\"\nfinally\n  let int:done = 1")]
    [InlineData("do\n  match open\n    case true\n      return \"open\"\nwhile false\nreturn \"shut\"")]
    [InlineData("each letter in \"ab\"\n  match open\n    case true\n      return \"open\"\nreturn \"shut\"")]
    public void MissingBoolArm_IsReportedWhereverTheMatchAppears(string body)
    {
        var diagnostic = Assert.Single(PatternDiagnostics(Compile(InFunction(body))));
        Assert.Equal(DiagnosticCode.NonExhaustiveMatch, diagnostic.Code);
        Assert.Contains("false", diagnostic.Message);
    }

    [Fact]
    public void MissingBoolArm_IsReportedInAClassMethod()
    {
        var source = """
            module M
              class Door
                func Gate public (bool:open) → string
                  !
                  return match open
                    case false → "shut"
            """;
        var diagnostic = Assert.Single(PatternDiagnostics(Compile(source)));
        Assert.Equal(DiagnosticCode.NonExhaustiveMatch, diagnostic.Code);
        Assert.Contains("true", diagnostic.Message);
    }

    [Fact]
    public void MissingBoolArm_IsAWarningInADefaultBuild()
    {
        // #1800 recorded "warning in this edition" for this check: the program still compiles.
        var diagnostic = Assert.Single(PatternDiagnostics(Compile(
            InFunction("return match open\n  case true → \"open\""))));
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
    }

    [Theory]
    [InlineData("return match open\n  case true → \"open\"\n  case false → \"shut\"")]
    [InlineData("return match open\n  case true → \"open\"\n  case _ → \"shut\"")]
    [InlineData("match open\n  case true\n    return \"open\"\n  case false\n    return \"shut\"")]
    public void CompleteBoolMatch_IsSilent(string body)
        => Assert.Empty(PatternDiagnostics(Compile(InFunction(body))));

    [Theory]
    [InlineData("case (or true false) → \"either\"")]
    [InlineData("case bool → \"either\"")]
    [InlineData("case (not true) → \"shut\"")]
    [InlineData("case true when open → \"open\"\n  case _ → \"shut\"")]
    public void BoolMatch_WithACaseTheCheckDoesNotModel_HasNoVerdict(string arms)
        => Assert.Empty(PatternDiagnostics(Compile(InFunction("return match open\n  " + arms))));

    [Fact]
    public void GuardedBoolArm_CoversNothing()
    {
        var diagnostic = Assert.Single(PatternDiagnostics(Compile(InFunction(
            "return match open\n  case true when open → \"open\"\n  case false → \"shut\""))));
        Assert.Equal(DiagnosticCode.NonExhaustiveMatch, diagnostic.Code);
        Assert.Contains("true", diagnostic.Message);
    }

    [Fact]
    public void MissingBoolArm_WithoutTheTypeChecker_HasNoVerdict()
    {
        var diagnostics = Compile(
            InFunction("return match open\n  case true → \"open\""),
            new CompilationOptions { EnableTypeChecking = false });
        Assert.Empty(PatternDiagnostics(diagnostics));
    }

    [Theory]
    [InlineData("bool?", "case true → 1")]
    [InlineData("int", "case 1 → 1")]
    [InlineData("string", "case \"a\" → 1")]
    public void OnlyABoolTarget_HasAnExhaustivenessVerdict(string type, string arm)
    {
        var source = $"module M\n  func Probe public ({type}:value) → int\n    !\n    return match value\n      {arm}";
        Assert.Empty(PatternDiagnostics(Compile(source)));
    }

    [Fact]
    public void MissingEnumMember_IsNotReported()
    {
        // Enum exhaustiveness is #1871, not this check: Calor0500 covers bool only.
        var source = SignalEnum + """
              func Delay public (Signal:signal) → int
                !
                return match signal
                  case Signal.Red → 30
                  case Signal.Amber → 5
            """;
        Assert.Empty(PatternDiagnostics(Compile(source)));
    }

    // Defect 3: a dotted constant arm was read as a catch-all binding, and every pattern
    // whose value the checker could not print shared one signature.

    [Fact]
    public void EnumConstantArms_InAStatementMatch_AreNotUnreachableOrDuplicate()
    {
        var source = SignalEnum + """
              func Delay public (Signal:signal) → int
                !
                var int:seconds = 0
                match signal
                  case Signal.Red
                    set seconds 30
                  case Signal.Amber
                    set seconds 5
                  case _
                    set seconds 1
                return seconds
            """;
        Assert.Empty(PatternDiagnostics(Compile(source)));
    }

    [Fact]
    public void EnumConstantArms_InAMatchExpression_AreNotUnreachableOrDuplicate()
    {
        var source = SignalEnum + """
              func Delay public (Signal:signal) → int
                !
                return match signal
                  case Signal.Red → 30
                  case Signal.Amber → 5
                  case _ → 1
            """;
        Assert.Empty(PatternDiagnostics(Compile(source)));
    }

    [Fact]
    public void RepeatedEnumConstantArm_IsOneDuplicate()
    {
        var source = SignalEnum + """
              func Delay public (Signal:signal) → int
                !
                var int:seconds = 0
                match signal
                  case Signal.Red
                    set seconds 30
                  case Signal.Amber
                    set seconds 5
                  case Signal.Red
                    set seconds 1
                  case _
                    set seconds 0
                return seconds
            """;
        var diagnostics = CheckOnly(source);
        var diagnostic = Assert.Single(PatternDiagnostics(diagnostics));
        Assert.Equal(DiagnosticCode.DuplicatePattern, diagnostic.Code);
        Assert.Equal(14, diagnostic.Span.Line);
    }

    [Fact]
    public void ArmAfterTheCatchAll_IsStillUnreachable()
    {
        var source = SignalEnum + """
              func Delay public (Signal:signal) → int
                !
                var int:seconds = 0
                match signal
                  case _
                    set seconds 1
                  case Signal.Red
                    set seconds 30
                return seconds
            """;
        var diagnostic = Assert.Single(PatternDiagnostics(CheckOnly(source)));
        Assert.Equal(DiagnosticCode.UnreachablePattern, diagnostic.Code);
    }

    [Theory]
    [InlineData("char", "'a'", "'b'")]
    [InlineData("string?", "null", "\"a\"")]
    [InlineData("int", "< 0", "> 10")]
    [InlineData("object", "{ Length: 1 }", "{ Length: 2 }")]
    [InlineData("object", "int", "string")]
    public void DifferentPatterns_AreNotDuplicates(string type, string first, string second)
        => Assert.Empty(PatternDiagnostics(CheckOnly(TwoArms(type, first, second))));

    [Theory]
    [InlineData("char", "'a'")]
    [InlineData("int", "1")]
    [InlineData("string", "\"a\"")]
    [InlineData("string?", "null")]
    [InlineData("object", "{ Length: 1 }")]
    public void RepeatedPattern_IsOneDuplicate(string type, string pattern)
    {
        var diagnostic = Assert.Single(PatternDiagnostics(CheckOnly(TwoArms(type, pattern, pattern))));
        Assert.Equal(DiagnosticCode.DuplicatePattern, diagnostic.Code);
    }

    private static string TwoArms(string type, string first, string second)
        => $"module M\n  func Probe public ({type}:value) → int\n    !\n    return match value\n"
            + $"      case {first} → 1\n      case {second} → 2\n      case _ → 0";

    /// <summary>Parses and runs the pattern checker alone, for programs that need not bind.</summary>
    private static IReadOnlyList<Diagnostic> CheckOnly(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics.Select(d => d.Message)));
        new PatternChecker(diagnostics).Check(module);
        return diagnostics.ToList();
    }

    // A declared union (#1643) is checked from the binder's record and stays an error; the
    // type checker also types the target as the union, and must not add a second report.
    private const string Pets = """
        module Pets
          record Cat (int:Age)
          record Dog (int:Age)
          record Bird (int:Age)
          union Pet (Cat, Dog, Bird)

        """;

    [Theory]
    [InlineData("  func Identify public (Pet:p) → int\n    !\n    return match p\n      case Cat c → 1\n      case Dog d → 2")]
    [InlineData("  func Identify public (Pet:p) → int\n    !\n    match p\n      case Cat c\n        return 1\n      case Dog d\n        return 2\n    return 0")]
    public void MissingUnionCase_IsOneError_WithTheTypeChecker(string function)
    {
        var result = Program.Compile(Pets + function, "pets.calr", new CompilationOptions());

        var report = Assert.Single(PatternDiagnostics(result.Diagnostics));
        Assert.Equal(DiagnosticCode.NonExhaustiveMatch, report.Code);
        Assert.Equal(DiagnosticSeverity.Error, report.Severity);
        Assert.EndsWith("Missing cases: Bird", report.Message);
    }

    [Fact]
    public void MissingBoolArm_BesideAUnionMatch_IsStillAWarning()
    {
        var source = Pets + """
              func Identify public (Pet:p) → int
                !
                return match p
                  case Cat c → 1
                  case Dog d → 2
              func Gate public (bool:open) → string
                !
                return match open
                  case true → "open"
            """;

        var reports = PatternDiagnostics(
            Program.Compile(source, "pets.calr", new CompilationOptions()).Diagnostics).ToList();

        Assert.Equal(2, reports.Count);
        var union = Assert.Single(reports, d => d.Severity == DiagnosticSeverity.Error);
        Assert.EndsWith("Missing cases: Bird", union.Message);
        var gate = Assert.Single(reports, d => d.Severity == DiagnosticSeverity.Warning);
        Assert.Equal(DiagnosticCode.NonExhaustiveMatch, gate.Code);
        Assert.EndsWith("Missing cases: false", gate.Message);
    }

    [Fact]
    public void ClassNamedLikeAUnion_IsNotCheckedAsTheUnion()
    {
        // The type checker resolves `Pet` by name alone and sees the module's union; the
        // binder resolves it in scope, to the nested class. The binder decides.
        var source = Pets + """
              class Shelter
                class Pet
                  field int:Age public
                func Describe public (Pet:p) → int
                  !
                  return match p
                    case { Age: 1 } → 1
            """;

        Assert.Empty(PatternDiagnostics(
            Program.Compile(source, "pets.calr", new CompilationOptions()).Diagnostics));
    }
}
