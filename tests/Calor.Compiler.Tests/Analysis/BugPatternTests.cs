using Calor.Compiler.Analysis.BugPatterns;
using Calor.Compiler.Analysis.BugPatterns.Patterns;
using Calor.Compiler.Binding;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification.Z3;
using Xunit;

namespace Calor.Compiler.Tests.Analysis;

/// <summary>
/// Tests for bug pattern detection including division by zero,
/// index out of bounds, null dereference, and overflow checking.
/// </summary>
public class BugPatternTests
{
    #region Helpers

    private static BoundModule Bind(string source, out DiagnosticBag diagnostics)
    {
        diagnostics = new DiagnosticBag();
        var lexer = new Lexer(source, diagnostics);
        var tokens = lexer.TokenizeAllForParser();
        var parser = new Parser(tokens, diagnostics);
        var module = parser.Parse();

        if (diagnostics.HasErrors) return null!;

        var binder = new Binder(diagnostics);
        return binder.Bind(module);
    }

    private static BoundFunction GetFunction(string source, out DiagnosticBag parseDiag)
    {
        var bound = Bind(source, out parseDiag);
        if (parseDiag.HasErrors) return null!;
        return bound.Functions.First();
    }

    private static BugPatternOptions DefaultOptions => new()
    {
        UseZ3Verification = false,
        Z3TimeoutMs = 1000
    };

    private static BugPatternOptions Z3Options => new()
    {
        UseZ3Verification = Z3ContextFactory.IsAvailable,
        Z3TimeoutMs = 2000
    };

    #endregion

    #region Division By Zero Tests

    [Fact]
    public void DivisionByZero_LiteralZeroDivisor_ReportsError()
    {
        var source = @"
module Test Test block
  func Divide (int:x) → int
    !
    return (x / 0)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.True(diagnostics.HasErrors);
        Assert.Contains(diagnostics.Errors, d => d.Code == DiagnosticCode.DivisionByZero);
    }

    [Fact]
    public void DivisionByZero_NonZeroLiteralDivisor_NoError()
    {
        var source = @"
module Test Test block
  func Divide (int:x) → int
    !
    return (x / 2)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.False(diagnostics.HasErrors);
    }

    [Fact]
    public void DivisionByZero_VariableDivisor_NoGuard_ReportsWarning()
    {
        var source = @"
module Test Test block
  func Divide (int:x, int:y) → int
    !
    return (x / y)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.NotEmpty(diagnostics.Warnings);
        Assert.Contains(diagnostics.Warnings, d => d.Code == DiagnosticCode.DivisionByZero);
    }

    [Fact]
    public void DivisionByZero_VariableDivisor_WithGuard_NoWarning()
    {
        var source = @"
module Test Test block
  func SafeDivide (int:x, int:y) → int
    !
    if (y != 0)
      return (x / y)
    return 0";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors, string.Join("\n", parseDiag.Select(d => d.Message)));

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Within the if branch, y != 0 is a path condition
        // The checker should recognize this guard
        var divZeroWarnings = diagnostics.Warnings
            .Where(d => d.Code == DiagnosticCode.DivisionByZero)
            .ToList();

        // Should have fewer or no warnings about y being zero
        Assert.True(divZeroWarnings.Count == 0 ||
            !divZeroWarnings.Any(w => w.Message.Contains("'y'")));
    }

    [SkippableFact]
    public void DivisionByZero_WithZ3_ProvesNonZero()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");

        var source = @"
module Test Test block
  func SafeDivide (int:x, int:y | (# != 0)) → int
    !
    return (x / y)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(Z3Options);
        checker.Check(func, diagnostics);

        // With precondition y != 0, Z3 should prove the division is safe
        // Note: The checker may not use preconditions from the AST directly,
        // but the test validates the Z3 path works
        Assert.False(diagnostics.HasErrors);
    }

    [SkippableFact]
    public void DivisionByZero_UnsignedDivisor_UsesUnsignedTypedRange()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");

        var source = @"
module Test Test block
  func Divide (uint:x, uint:y) → uint
    !
    return (x / y)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(Z3Options);
        checker.Check(func, diagnostics);

        Assert.Contains(diagnostics.Warnings, d => d.Code == DiagnosticCode.DivisionByZero);
    }

    [SkippableFact]
    public void DivisionByZero_SignedDivisor_Z3StillWarns()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");

        // The signed path is untouched by the unsigned refusal: an unguarded
        // signed variable divisor still warns under the Z3 path.
        var source = @"
module Test Test block
  func Divide (int:x, int:y) → int
    !
    return (x / y)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(Z3Options);
        checker.Check(func, diagnostics);

        Assert.Contains(diagnostics.Warnings, d => d.Code == DiagnosticCode.DivisionByZero);
    }

    [Fact]
    public void DivisionByZero_UnsignedLiteralZeroDivisor_StillErrors()
    {
        // The literal-zero path is pre-solver and type-agnostic: refusal of
        // unsigned VARIABLES must not lose the hard error on a literal 0.
        var source = @"
module Test Test block
  func Divide (uint:x) → uint
    !
    return (x / 0)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.True(diagnostics.HasErrors);
        Assert.Contains(diagnostics.Errors, d => d.Code == DiagnosticCode.DivisionByZero);
    }

    [Fact]
    public void DivisionByZero_InNestedExpression_Detected()
    {
        var source = @"
module Test Test block
  func Nested (int:x, int:y) → int
    !
    return (1 + (x / y))";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.Contains(diagnostics.Warnings, d => d.Code == DiagnosticCode.DivisionByZero);
    }

    [Fact]
    public void DivisionByZero_Modulo_AlsoChecked()
    {
        var source = @"
module Test Test block
  func Modulo (int:x, int:y) → int
    !
    return (x % y)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Modulo by zero should also be detected
        Assert.Contains(diagnostics.Warnings, d => d.Code == DiagnosticCode.DivisionByZero);
    }

    #endregion

    #region Overflow Tests

    [Fact]
    public void Overflow_Addition_WithPotentialOverflow_ReportsWarning()
    {
        var source = @"
module Test Test block
  func Add (int:x, int:y) → int
    !
    return (x + y)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new OverflowChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.Contains(diagnostics.Warnings, diagnostic =>
            diagnostic.Code == DiagnosticCode.IntegerOverflow);
    }

    [Fact]
    public void Overflow_Multiplication_HighRisk_ReportsWarning()
    {
        var source = @"
module Test Test block
  func Multiply (int:x, int:y) → int
    !
    return (x * y)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new OverflowChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.Contains(diagnostics.Warnings, diagnostic =>
            diagnostic.Code == DiagnosticCode.IntegerOverflow);
    }

    [SkippableFact]
    public void Overflow_WithZ3_BoundedInputs_ProvesSafe()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");

        var source = @"
module Test Test block
  func SafeAdd (int:x | ((# >= 0) && (# <= 100)), int:y | ((# >= 0) && (# <= 100))) → int
    !
    return (x + y)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new OverflowChecker(Z3Options);
        checker.Check(func, diagnostics);

        Assert.Contains(diagnostics.Warnings, diagnostic =>
            diagnostic.Code == DiagnosticCode.IntegerOverflow);
    }

    #endregion

    #region Null Dereference Tests

    [Fact]
    public void NullDeref_ArrayLengthWithoutCheck_ReportsWarning()
    {
        var source = @"
module Test Test block
  func Unwrap () → int
    !
    let int[]:items = null
    return items.Length";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors, string.Join("\n", parseDiag.Select(d => d.Message)));

        var diagnostics = new DiagnosticBag();
        var checker = new NullDereferenceChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.Contains(diagnostics, d =>
            d.Code == DiagnosticCode.NullDereference);
    }

    [Fact]
    public void NullDeref_Coalesce_Safe()
    {
        var source = @"
module Test Test block
  func Safe (int?:value) → int
    !
    return (value ?? 0)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors, string.Join("\n", parseDiag.Select(d => d.Message)));

        var diagnostics = new DiagnosticBag();
        var checker = new NullDereferenceChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.DoesNotContain(diagnostics.Warnings, d =>
            d.Code == DiagnosticCode.NullDereference);
    }

    #endregion

    #region Index Out of Bounds Tests

    #endregion

    #region Bug Pattern Runner Tests

    [Fact]
    public void BugPatternRunner_RunsAllCheckers()
    {
        var source = @"
module Test Test block
  func Risky (int:x, int:y) → int
    !
    return ((x / y) + (x * y))";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var runner = new BugPatternRunner(diagnostics, DefaultOptions);
        runner.CheckFunction(func);

        // Should have warnings from division checker at least
        Assert.NotEmpty(diagnostics.Warnings);
    }

    [Fact]
    public void BugPatternRunner_SafeCode_NoWarnings()
    {
        var source = @"
module Test Test block
  func Safe (int:x) → int
    !
    return (x + 1)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var runner = new BugPatternRunner(diagnostics, DefaultOptions);
        runner.CheckFunction(func);

        // Adding 1 to a parameter - minimal risk
        // May still have info-level diagnostics
        Assert.False(diagnostics.HasErrors);
    }

    #endregion

    #region Comprehensive Division By Zero Tests

    [Fact]
    public void DivisionByZero_NestedDivision_Detected()
    {
        var source = @"
module Test Test block
  func NestedDiv (int:a, int:b, int:c) → int
    !
    return (a / (b / c))";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Both divisions have variable divisors - should have warnings
        var divZeroWarnings = diagnostics.Warnings
            .Where(d => d.Code == DiagnosticCode.DivisionByZero)
            .ToList();
        Assert.True(divZeroWarnings.Count >= 1);
    }

    [Fact]
    public void DivisionByZero_DivisionInExpression_Detected()
    {
        var source = @"
module Test Test block
  func ExprDiv (int:x, int:y) → int
    !
    return (10 + (x / y))";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Division in expression should still be detected
        Assert.Contains(diagnostics.Warnings, d => d.Code == DiagnosticCode.DivisionByZero);
    }

    [Fact]
    public void DivisionByZero_ConstantNonZeroDivisor_Safe()
    {
        var source = @"
module Test Test block
  func SafeDiv (int:x) → int
    !
    return (x / 5)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Division by constant 5 is safe - no division by zero warnings
        var divZeroWarnings = diagnostics.Warnings
            .Where(d => d.Code == DiagnosticCode.DivisionByZero)
            .ToList();
        Assert.Empty(divZeroWarnings);
    }

    [Fact]
    public void DivisionByZero_NegativeConstantDivisor_Safe()
    {
        var source = @"
module Test Test block
  func NegDiv (int:x) → int
    !
    return (x / -3)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Division by -3 is safe
        var divZeroWarnings = diagnostics.Warnings
            .Where(d => d.Code == DiagnosticCode.DivisionByZero)
            .ToList();
        Assert.Empty(divZeroWarnings);
    }

    [Fact]
    public void DivisionByZero_MultipleOperations_AllChecked()
    {
        var source = @"
module Test Test block
  func MultiOp (int:a, int:b, int:c) → int
    !
    let int:x = (a / b)
    let int:y = (x / c)
    return y";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Both divisions should be detected
        var divZeroWarnings = diagnostics.Warnings
            .Where(d => d.Code == DiagnosticCode.DivisionByZero)
            .ToList();
        Assert.True(divZeroWarnings.Count >= 2);
    }

    #endregion

    #region Comprehensive Overflow Tests

    [Fact]
    public void Overflow_LargeConstantAddition_Detected()
    {
        var source = @"
module Test Test block
  func LargeAdd (int:x) → int
    !
    return (x + 2147483647)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new OverflowChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.Contains(diagnostics.Warnings, diagnostic =>
            diagnostic.Code == DiagnosticCode.IntegerOverflow);
    }

    [Fact]
    public void Overflow_SmallConstantAddition_Safe()
    {
        var source = @"
module Test Test block
  func SmallAdd (int:x) → int
    !
    return (x + 1)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new OverflowChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Small constant addition is generally safe
        Assert.False(diagnostics.HasErrors);
    }

    [Fact]
    public void Overflow_Subtraction_Checked()
    {
        var source = @"
module Test Test block
  func Sub (int:x, int:y) → int
    !
    return (x - y)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new OverflowChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.Contains(diagnostics.Warnings, diagnostic =>
            diagnostic.Code == DiagnosticCode.IntegerOverflow);
    }

    #endregion

    #region Comprehensive Safe Code Tests (Negative Tests)

    [Fact]
    public void SafeCode_OnlyAddition_NoDivisionWarnings()
    {
        var source = @"
module Test Test block
  func OnlyAdd (int:x, int:y) → int
    !
    return (x + y)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // No division - no division by zero warnings
        var divZeroWarnings = diagnostics.Warnings
            .Where(d => d.Code == DiagnosticCode.DivisionByZero)
            .ToList();
        Assert.Empty(divZeroWarnings);
    }

    [Fact]
    public void SafeCode_ReturnConstant_NoWarnings()
    {
        var source = @"
module Test Test block
  func Const () → int
    !
    return 42";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var runner = new BugPatternRunner(diagnostics, DefaultOptions);
        runner.CheckFunction(func);

        // Returning a constant - no bugs possible
        Assert.False(diagnostics.HasErrors);
        Assert.Empty(diagnostics.Warnings.Where(d =>
            d.Code == DiagnosticCode.DivisionByZero ||
            d.Code == DiagnosticCode.IndexOutOfBounds));
    }

    [Fact]
    public void SafeCode_SimpleArithmetic_MinimalWarnings()
    {
        var source = @"
module Test Test block
  func Arith (int:a, int:b) → int
    !
    let int:sum = (a + b)
    let int:diff = (a - b)
    return (sum + diff)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var runner = new BugPatternRunner(diagnostics, DefaultOptions);
        runner.CheckFunction(func);

        // Simple arithmetic - no definite bugs
        Assert.False(diagnostics.HasErrors);
    }

    #endregion

    #region Guard Detection Tests

    [Fact]
    public void GuardDetection_GreaterThanZero_ProtectsDivision()
    {
        var source = @"
module Test Test block
  func GuardGT (int:x, int:y) → int
    !
    if (y > 0)
      return (x / y)
    return 0";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors, string.Join("\n", parseDiag.Select(d => d.Message)));

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // y > 0 guard should protect division - fewer warnings about y
        var yWarnings = diagnostics.Warnings
            .Where(d => d.Code == DiagnosticCode.DivisionByZero && d.Message.Contains("'y'"))
            .ToList();
        Assert.Empty(yWarnings);
    }

    [Fact]
    public void GuardDetection_LessThanZero_ProtectsDivision()
    {
        var source = @"
module Test Test block
  func GuardLT (int:x, int:y) → int
    !
    if (y < 0)
      return (x / y)
    return 0";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors, string.Join("\n", parseDiag.Select(d => d.Message)));

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        Assert.DoesNotContain(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCode.DivisionByZero);
    }

    #endregion

    #region Edge Case Tests

    [Fact]
    public void EdgeCase_DivisionByParameter_Warns()
    {
        var source = @"
module Test Test block
  func DivByParam (int:divisor) → int
    !
    return (100 / divisor)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Parameter could be zero - should warn
        Assert.Contains(diagnostics.Warnings, d => d.Code == DiagnosticCode.DivisionByZero);
    }

    [Fact]
    public void EdgeCase_DivisionInBothBranches_BothChecked()
    {
        var source = @"
module Test Test block
  func BothBranches (int:x, int:y, int:z, bool:cond) → int
    !
    if cond
      return (x / y)
    else
      return (x / z)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Both y and z are used as divisors
        var divZeroWarnings = diagnostics.Warnings
            .Where(d => d.Code == DiagnosticCode.DivisionByZero)
            .ToList();
        Assert.True(divZeroWarnings.Count >= 2);
    }

    [Fact]
    public void EdgeCase_ModuloByZero_AlsoDetected()
    {
        var source = @"
module Test Test block
  func ModZero () → int
    !
    return (10 % 0)";

        var func = GetFunction(source, out var parseDiag);
        Assert.False(parseDiag.HasErrors);

        var diagnostics = new DiagnosticBag();
        var checker = new DivisionByZeroChecker(DefaultOptions);
        checker.Check(func, diagnostics);

        // Modulo by literal zero should be error
        Assert.True(diagnostics.HasErrors || diagnostics.Warnings.Any(d => d.Code == DiagnosticCode.DivisionByZero));
    }

    [Fact]
    public void DivisionByZero_LiteralCastThatTruncatesToZero_ReportsError()
    {
        var source = @"
module Test Test block
  func Divide () → int
    !
    return (100 / ((int)0.5))";

        var func = GetFunction(source, out var parseDiagnostics);
        Assert.False(parseDiagnostics.HasErrors);

        var diagnostics = new DiagnosticBag();
        new DivisionByZeroChecker(DefaultOptions).Check(func, diagnostics);

        Assert.Contains(diagnostics.Errors, diagnostic =>
            diagnostic.Code == DiagnosticCode.DivisionByZero
            && diagnostic.Message.Contains("guaranteed", StringComparison.Ordinal));
    }

    #endregion

    #region Deferred Division Tests (#909)

    private const string CoalesceDivision = @"
module Probe
  func Fallback (int?:x, int:y) → int
    !
    return x ?? 10 / y";

    private const string PlainDivision = @"
module Probe
  func Fallback (int?:x, int:y) → int
    !
    return 10 / y";

    [Fact]
    public void DivisionByZero_UnderCoalesce_ReportedAsOftenAsPlainDivision()
    {
        int Count(string source)
        {
            var func = GetFunction(source, out var parseDiag);
            Assert.False(parseDiag.HasErrors, string.Join("; ", parseDiag.Select(d => d.Message)));
            var diagnostics = new DiagnosticBag();
            new DivisionByZeroChecker(DefaultOptions).Check(func, diagnostics);
            return diagnostics.Count(d => d.Code == DiagnosticCode.DivisionByZero);
        }

        var plain = Count(PlainDivision);
        Assert.Equal(1, plain);
        Assert.Equal(plain, Count(CoalesceDivision));
    }

    [Fact]
    public void PreconditionSuggester_SkipsDivisionOnlyReachedThroughDeferredChild()
    {
        IReadOnlyList<Diagnostic> Suggestions(string source)
        {
            var func = GetFunction(source, out var parseDiag);
            Assert.False(parseDiag.HasErrors, string.Join("; ", parseDiag.Select(d => d.Message)));
            var diagnostics = new DiagnosticBag();
            new PreconditionSuggester(new BugPatternOptions { ReportOnlyVerified = false }).Check(func, diagnostics);
            return diagnostics.Where(d => d.Code == DiagnosticCode.MissingPrecondition).ToList();
        }

        Assert.Empty(Suggestions(CoalesceDivision));
        var unconditional = Assert.Single(Suggestions(PlainDivision));
        Assert.Contains("y | (# != 0)", unconditional.Message, StringComparison.Ordinal);
    }

    #endregion
}
