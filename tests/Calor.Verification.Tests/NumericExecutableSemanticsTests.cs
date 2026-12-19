using System.Runtime.CompilerServices;
using Calor.Compiler.Ast;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using Calor.Compiler.Verification.Obligations;
using Microsoft.CSharp.RuntimeBinder;
using Xunit;

namespace Calor.Verification.Tests;

public sealed class NumericExecutableSemanticsTests
{
    [SkippableFact]
    public void SubstitutionPreservesRuntimePromotionWithoutChangingTheSourceExpression()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        using var context = Z3ContextFactory.Create();
        var translator = new ContractTranslator(context);
        translator.DeclareVariable("x", "u32");
        ExpressionNode Sum(ExpressionNode operand) => new BinaryOperationNode(Span, BinaryOperator.Add,
            Reference("x"), new BinaryOperationNode(Span, BinaryOperator.Add, operand, Literal(1)));
        foreach (var value in new ExpressionNode[] { Literal(1),
            new BinaryOperationNode(Span, BinaryOperator.Subtract, Literal(3), Literal(2)) })
        {
            var substituted = FactCollector.SubstituteCallParameters(Sum(Reference("k")),
                new Dictionary<string, ExpressionNode> { ["x"] = Reference("x"), ["k"] = value });
            Assert.NotNull(substituted);
            Assert.Equal(64u, translator.TranslateBitVecExpr(substituted)!.SortSize);
            Assert.Equal(64u, translator.TranslateBitVecExpr(translator.NormalizeBclExpression(substituted))!.SortSize);
            Assert.Equal(32u, translator.TranslateBitVecExpr(Sum(value))!.SortSize);
        }
        Assert.Equal(64u, translator.TranslateBitVecExpr(Sum(Literal(-3)))!.SortSize);
        Assert.Equal(64u, translator.TranslateBitVecExpr(Sum(Literal(1L)))!.SortSize);
    }

    [SkippableFact]
    public void WrappingCallerFactIsSatisfiable()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        using var context = Z3ContextFactory.Create();
        using var verifier = new Z3Verifier(context, checkIntegerOverflow: false);
        var sum = new BinaryOperationNode(Span, BinaryOperator.Add, Reference("x"),
            new BinaryOperationNode(Span, BinaryOperator.Add, Literal(1), Literal(1)));
        var wraps = Requires(new BinaryOperationNode(Span, BinaryOperator.LessThan, sum, Reference("x")));
        var result = verifier.VerifyPostcondition([("x", "u32")], "bool", [wraps],
            Ensures(Equal(Reference("x"), Literal(0))));
        Assert.Equal(ProofStatus.Refuted, result.EffectiveOutcome.Status);
    }

    [SkippableFact]
    public void OldPromotionProofCannotBeServedFromDisk()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var cache = new VerificationCache(new VerificationCacheOptions { CacheDirectory = directory.FullName });
            var parameters = new[] { ("x", "u32") };
            var sum = new BinaryOperationNode(Span, BinaryOperator.Add, Reference("x"),
                new BinaryOperationNode(Span, BinaryOperator.Add, Literal(1), Literal(1)));
            var pre = Requires(new BinaryOperationNode(Span, BinaryOperator.GreaterThan, sum, Reference("x")));
            cache.CachePreconditionResult(parameters, pre, new(ContractVerificationStatus.Proven));
            Assert.True(cache.TryGetPreconditionResult(parameters, pre, out _));
            var file = Assert.Single(directory.GetFiles("*.json", SearchOption.AllDirectories));
            var json = File.ReadAllText(file.FullName);
            Assert.Contains(ContractTranslator.SemanticsVersion, json);
            File.WriteAllText(file.FullName, json.Replace(ContractTranslator.SemanticsVersion, "z3-executable-semantics-v22"));
            Assert.False(cache.TryGetPreconditionResult(parameters, pre, out _));
            File.WriteAllText(file.FullName, json.Replace(VerificationCacheEntry.CurrentFormatVersion, "1.26"));
            Assert.False(cache.TryGetPreconditionResult(parameters, pre, out _));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static readonly TextSpan Span = TextSpan.Empty;
    private static readonly AttributeCollection Attributes = new();
    private static readonly BinaryOperator[] Operators =
    [
        BinaryOperator.Add,
        BinaryOperator.Subtract,
        BinaryOperator.Multiply,
        BinaryOperator.Divide,
        BinaryOperator.Modulo,
        BinaryOperator.Equal,
        BinaryOperator.NotEqual,
        BinaryOperator.LessThan,
        BinaryOperator.LessOrEqual,
        BinaryOperator.GreaterThan,
        BinaryOperator.GreaterOrEqual,
        BinaryOperator.BitwiseAnd,
        BinaryOperator.BitwiseOr,
        BinaryOperator.BitwiseXor,
        BinaryOperator.LeftShift,
        BinaryOperator.RightShift
    ];

    [SkippableFact]
    public void IntegralOperatorsMatchExecutableCSharpSemantics()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        IntegralOperatorsMatchExecutableCSharpSemanticsCore();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void IntegralOperatorsMatchExecutableCSharpSemanticsCore()
    {
        using var context = Z3ContextFactory.Create();
        using var verifier = new Z3Verifier(context);

        foreach (var (leftType, leftValues) in IntegralValues())
        {
            foreach (var (rightType, rightValues) in IntegralValues())
            {
                foreach (var left in leftValues)
                {
                    foreach (var right in rightValues)
                    {
                        foreach (var op in Operators)
                            VerifyCase(verifier, leftType, left, rightType, right, op);
                    }
                }

            }
        }
    }

    [SkippableFact]
    public void UnaryNegationMatchesExecutableCSharpSemantics()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");
        UnaryNegationMatchesExecutableCSharpSemanticsCore();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UnaryNegationMatchesExecutableCSharpSemanticsCore()
    {
        using var context = Z3ContextFactory.Create();
        using var verifier = new Z3Verifier(context);

        foreach (var (type, values) in IntegralValues())
        {
            foreach (var value in values)
            {
                object? runtimeResult = null;
                Exception? runtimeError = null;
                try
                {
                    dynamic operand = value;
                    runtimeResult = checked(-operand);
                }
                catch (Exception error) when (error is RuntimeBinderException or OverflowException)
                {
                    runtimeError = error;
                }

                var negation = new UnaryOperationNode(
                    Span,
                    UnaryOperator.Negate,
                    Reference("value"));
                var result = verifier.VerifyPostcondition(
                    [("value", type)],
                    "bool",
                    [Requires(Equal(Reference("value"), Literal(value)))],
                    Ensures(Equal(negation, Literal(runtimeResult ?? 0))));
                var label = $"-{type}({value})";

                if (IsNarrow(type))
                {
                    // #1413 (S2 R-NUM, frozen row NUM-NARROW-ARITH / divergence D1): negation of a
                    // sub-32-bit operand is refused, whatever C# computes.
                    Assert.True(
                        result.Status == ContractVerificationStatus.Unsupported,
                        $"{label}: narrow negation must be refused (D1), got {result.Status}");
                    continue;
                }

                if (runtimeError is RuntimeBinderException)
                {
                    Assert.True(
                        result.Status == ContractVerificationStatus.Unsupported,
                        $"{label}: C# rejects the expression but verification returned {result.Status}");
                }
                else if (runtimeError is not null)
                {
                    Assert.True(
                        result.Status != ContractVerificationStatus.Proven,
                        $"{label}: C# throws {runtimeError.GetType().Name} but verification returned Proven");
                }
                else
                {
                    AssertExpectedVerdict(result, label, OverflowSensitive(type, null, null));
                    Assert.False(
                        result.EffectiveOutcome.IsVacuous,
                        $"{label}: operand constraints were unsatisfiable, so the proof tested no runtime value");
                }
            }
        }
    }

    private static void VerifyCase(
        Z3Verifier verifier,
        string leftType,
        object leftValue,
        string rightType,
        object rightValue,
        BinaryOperator op)
    {
        object? runtimeResult = null;
        Exception? runtimeError = null;
        try
        {
            runtimeResult = EvaluateDynamic(leftValue, rightValue, op);
        }
        catch (Exception error) when (error is RuntimeBinderException
                                      or DivideByZeroException
                                      or OverflowException)
        {
            runtimeError = error;
        }

        var operation = new BinaryOperationNode(
            Span,
            op,
            Reference("left"),
            Reference("right"));
        ExpressionNode condition = runtimeResult is bool expectedBoolean
            ? expectedBoolean
                ? operation
                : new UnaryOperationNode(Span, UnaryOperator.Not, operation)
            : Equal(operation, Literal(runtimeResult ?? 0));
        var result = verifier.VerifyPostcondition(
            [("left", leftType), ("right", rightType)],
            "bool",
            [
                Requires(Equal(Reference("left"), Literal(leftValue))),
                Requires(Equal(Reference("right"), Literal(rightValue)))
            ],
            Ensures(condition));

        var label = $"{leftType}({leftValue}) {op} {rightType}({rightValue})";
        if (IsNarrow(leftType) && IsNarrow(rightType) && op is BinaryOperator.Add or BinaryOperator.Subtract
                or BinaryOperator.Multiply or BinaryOperator.Divide or BinaryOperator.Modulo
                or BinaryOperator.LeftShift or BinaryOperator.RightShift)
        {
            // #1413 (S2 R-NUM, frozen row NUM-NARROW-ARITH / divergence D1): arithmetic and shifts
            // whose operands are both sub-32-bit are refused, whatever C# computes.
            Assert.True(
                result.Status == ContractVerificationStatus.Unsupported,
                $"{label}: narrow arithmetic must be refused (D1), got {result.Status}");
            return;
        }

        if (runtimeError is RuntimeBinderException)
        {
            Assert.True(
                result.Status == ContractVerificationStatus.Unsupported,
                $"{label}: C# rejects the expression but verification returned {result.Status}");
            return;
        }

        if (runtimeError is not null)
        {
            Assert.True(
                result.Status != ContractVerificationStatus.Proven,
                $"{label}: C# throws {runtimeError.GetType().Name} but verification returned Proven");
            return;
        }

        AssertExpectedVerdict(result, label, OverflowSensitive(leftType, rightType, op));
        Assert.False(
            result.EffectiveOutcome.IsVacuous,
            $"{label}: operand constraint was unsatisfiable, so the proof tested no runtime value");
    }

    private static bool IsNarrow(string type) => type is "i8" or "u8" or "i16" or "u16";

    /// <summary>
    /// #1413 (S2 R-NUM, frozen row NUM-OVERFLOW-CHECKED: "Assumed (checked-arithmetic)"): a checked
    /// operation that throws for SOME operand values of its types is overflow-sensitive and must be
    /// Assumed with exactly the checked-arithmetic assumption, even though the preconditions fix
    /// values that do not throw; every other case must be Proven. The oracle is C# itself: the
    /// operation is evaluated on the boundary values of both types.
    /// </summary>
    private static void AssertExpectedVerdict(Calor.Compiler.Verification.Z3.ContractVerificationResult result, string label, bool sensitive)
    {
        var outcome = result.EffectiveOutcome;
        if (sensitive)
            Assert.True(
                outcome.Status == ProofStatus.Assumed && outcome.Assumptions.SequenceEqual([Z3Verifier.CheckedArithmeticAssumption]),
                $"{label}: overflow-sensitive, expected Assumed (checked-arithmetic), got {outcome.Status} [{string.Join("; ", outcome.Assumptions)}]");
        else
            Assert.True(
                outcome.Status == ProofStatus.Proven,
                $"{label}: expected Proven, got {outcome.Status} [{string.Join("; ", outcome.Assumptions)}]: {result.CounterexampleDescription}");
    }

    private static bool OverflowSensitive(string leftType, string? rightType, BinaryOperator? op)
    {
        var lefts = Boundaries(leftType);
        if (op is null)
            return lefts.Any(value => Throws(() => { dynamic operand = value; return checked(-operand); }));
        // Division and modulo throw for a zero divisor and for MinValue / -1 in checked and unchecked
        // code alike; the verifier carries those as contract-division conditions (D8), not as
        // checked-arithmetic, so they are not part of the NUM-OVERFLOW-CHECKED shape.
        if (op is not (BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply))
            return false;
        return lefts.Any(left => Boundaries(rightType!).Any(right => Throws(() => EvaluateDynamic(left, right, op.Value))));
    }

    private static bool Throws(Func<object> evaluate)
    {
        try
        {
            evaluate();
            return false;
        }
        catch (DivideByZeroException)
        {
            return false; // a zero divisor is the separate contract-division condition, not overflow
        }
        catch (OverflowException)
        {
            return true;
        }
    }

    private static object[] Boundaries(string type) => type switch
    {
        "i32" => [int.MinValue, -1, 0, 1, int.MaxValue],
        "u32" => [0U, 1U, uint.MaxValue],
        "i64" => [long.MinValue, -1L, 0L, 1L, long.MaxValue],
        "u64" => [0UL, 1UL, ulong.MaxValue],
        "i8" => [sbyte.MinValue, (sbyte)-1, (sbyte)0, (sbyte)1, sbyte.MaxValue],
        "u8" => [(byte)0, (byte)1, byte.MaxValue],
        "i16" => [short.MinValue, (short)-1, (short)0, (short)1, short.MaxValue],
        "u16" => [(ushort)0, (ushort)1, ushort.MaxValue],
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    private static object EvaluateDynamic(object left, object right, BinaryOperator op)
    {
        // Match the checked operations emitted by the production backend.
        dynamic dynamicLeft = left;
        dynamic dynamicRight = right;
        return op switch
        {
            BinaryOperator.Add => checked(dynamicLeft + dynamicRight),
            BinaryOperator.Subtract => checked(dynamicLeft - dynamicRight),
            BinaryOperator.Multiply => checked(dynamicLeft * dynamicRight),
            BinaryOperator.Divide => dynamicLeft / dynamicRight,
            BinaryOperator.Modulo => dynamicLeft % dynamicRight,
            BinaryOperator.Equal => dynamicLeft == dynamicRight,
            BinaryOperator.NotEqual => dynamicLeft != dynamicRight,
            BinaryOperator.LessThan => dynamicLeft < dynamicRight,
            BinaryOperator.LessOrEqual => dynamicLeft <= dynamicRight,
            BinaryOperator.GreaterThan => dynamicLeft > dynamicRight,
            BinaryOperator.GreaterOrEqual => dynamicLeft >= dynamicRight,
            BinaryOperator.BitwiseAnd => dynamicLeft & dynamicRight,
            BinaryOperator.BitwiseOr => dynamicLeft | dynamicRight,
            BinaryOperator.BitwiseXor => dynamicLeft ^ dynamicRight,
            BinaryOperator.LeftShift => dynamicLeft << dynamicRight,
            BinaryOperator.RightShift => dynamicLeft >> dynamicRight,
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null)
        };
    }

    private static IEnumerable<(string Type, object[] Values)> IntegralValues()
    {
        yield return ("i8", [sbyte.MinValue, (sbyte)0, sbyte.MaxValue]);
        yield return ("u8", [(byte)0, (byte)1, byte.MaxValue]);
        yield return ("i16", [short.MinValue, (short)0, short.MaxValue]);
        yield return ("u16", [(ushort)0, (ushort)1, ushort.MaxValue]);
        yield return ("i32", [int.MinValue, 0, int.MaxValue]);
        yield return ("u32", [0U, 1U, uint.MaxValue]);
        yield return ("i64", [long.MinValue, 0L, long.MaxValue]);
        yield return ("u64", [0UL, 1UL, ulong.MaxValue]);
    }

    private static ReferenceNode Reference(string name) => new(Span, name);

    private static BinaryOperationNode Equal(ExpressionNode left, ExpressionNode right) =>
        new(Span, BinaryOperator.Equal, left, right);

    private static RequiresNode Requires(ExpressionNode condition) =>
        new(Span, condition, null, Attributes);

    private static EnsuresNode Ensures(ExpressionNode condition) =>
        new(Span, condition, null, Attributes);

    private static IntLiteralNode Literal(object value) => value switch
    {
        sbyte number => new IntLiteralNode(Span, number),
        byte number => new IntLiteralNode(Span, number),
        short number => new IntLiteralNode(Span, number),
        ushort number => new IntLiteralNode(Span, number),
        int number => new IntLiteralNode(Span, number),
        uint number => new IntLiteralNode(Span, number, false, true, number),
        long number => new IntLiteralNode(Span, number) { IsLong = true },
        ulong number => new IntLiteralNode(Span, unchecked((long)number), false, true, number)
        {
            IsLong = true
        },
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Not an integral value.")
    };
}
