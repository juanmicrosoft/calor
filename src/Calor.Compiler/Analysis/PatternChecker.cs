using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.TypeChecking;

namespace Calor.Compiler.Analysis;

/// <summary>
/// Checks pattern matching expressions for exhaustiveness and unreachable patterns.
/// This ensures that agents know all cases are handled and no dead code exists.
/// </summary>
public sealed class PatternChecker
{
    private readonly DiagnosticBag _diagnostics;
    private readonly TypeEnvironment _typeEnv;

    public PatternChecker(DiagnosticBag diagnostics, TypeEnvironment? typeEnv = null)
    {
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _typeEnv = typeEnv ?? new TypeEnvironment();
    }

    /// <summary>
    /// Check all match expressions and statements in a module for exhaustiveness.
    /// </summary>
    public void Check(ModuleNode module)
    {
        if (!module.Items.Any(item => item is UnionTypeDefinitionNode))
        {
            CheckFunctions(module);
            return;
        }
        var binder = new Binder(new DiagnosticBag());
        binder.Bind(module);
        Check(module, binder.UnionMatches);
    }

    internal void Check(ModuleNode module, IReadOnlyDictionary<AstNode, UnionTypeDefinitionNode> unionMatches)
    {
        CheckFunctions(module);
        // Use the binder's scoped target for both forms, without enabling new bool checks.
        foreach (var (match, declaration) in unionMatches)
        {
            var cases = match switch
            {
                MatchStatementNode statement => statement.Cases,
                MatchExpressionNode expression => expression.Cases,
                _ => throw new InvalidOperationException("Expected a match node.")
            };
            CheckTypeExhaustiveness(UnionType.FromDeclaration(declaration), cases, match.Span);
        }
    }

    private void CheckFunctions(ModuleNode module)
    {
        foreach (var func in module.Functions)
        {
            CheckFunction(func);
        }
    }

    private void CheckFunction(FunctionNode func)
    {
        foreach (var stmt in func.Body)
        {
            CheckStatement(stmt);
        }
    }

    private void CheckStatement(StatementNode stmt)
    {
        switch (stmt)
        {
            case MatchStatementNode match:
                CheckMatchExhaustiveness(match.Target, match.Cases, match.Span);
                foreach (var c in match.Cases)
                {
                    foreach (var s in c.Body)
                        CheckStatement(s);
                }
                break;

            case IfStatementNode ifStmt:
                foreach (var s in ifStmt.ThenBody)
                    CheckStatement(s);
                foreach (var elseIf in ifStmt.ElseIfClauses)
                    foreach (var s in elseIf.Body)
                        CheckStatement(s);
                if (ifStmt.ElseBody != null)
                    foreach (var s in ifStmt.ElseBody)
                        CheckStatement(s);
                break;

            case ForStatementNode forStmt:
                foreach (var s in forStmt.Body)
                    CheckStatement(s);
                break;

            case WhileStatementNode whileStmt:
                foreach (var s in whileStmt.Body)
                    CheckStatement(s);
                break;
        }
    }

    /// <summary>
    /// Check a match for exhaustiveness and unreachable patterns. Non-exhaustive
    /// matches over known sum types emit <see cref="DiagnosticCode.NonExhaustiveMatch"/>
    /// at Error severity.
    /// </summary>
    private void CheckMatchExhaustiveness(
        ExpressionNode target,
        IReadOnlyList<MatchCaseNode> cases,
        Parsing.TextSpan matchSpan)
    {
        // Step 1: Detect the target type
        var targetType = InferTargetType(target);

        // Step 2: Check for unreachable patterns (patterns after wildcard/catch-all)
        CheckUnreachablePatterns(cases);

        // Step 3: Check exhaustiveness based on type
        CheckTypeExhaustiveness(targetType, cases, matchSpan);
    }

    private CalorType InferTargetType(ExpressionNode target)
    {
        // Simple type inference for pattern matching targets
        return target switch
        {
            ReferenceNode refNode => _typeEnv.LookupVariable(refNode.Name) ?? ErrorType.Instance,
            IntLiteralNode => PrimitiveType.Int,
            FloatLiteralNode => PrimitiveType.Float,
            BoolLiteralNode => PrimitiveType.Bool,
            StringLiteralNode => PrimitiveType.String,
            _ => ErrorType.Instance
        };
    }

    /// <summary>
    /// Check for patterns that can never be reached (after wildcards, duplicates).
    /// </summary>
    private void CheckUnreachablePatterns(IReadOnlyList<MatchCaseNode> cases)
    {
        var seenCatchAll = false;
        var seenLiterals = new HashSet<string>();
        var seenPatternSignatures = new HashSet<string>();

        for (var i = 0; i < cases.Count; i++)
        {
            var matchCase = cases[i];
            var pattern = matchCase.Pattern;
            var hasGuard = matchCase.Guard != null;

            // Patterns with guards don't make subsequent patterns unreachable
            if (hasGuard) continue;

            // Check if this pattern is unreachable due to previous patterns
            if (seenCatchAll)
            {
                _diagnostics.ReportWarning(
                    pattern.Span,
                    DiagnosticCode.UnreachablePattern,
                    "This pattern is unreachable because a previous pattern already matches all values");
            }

            // Get the signature of this pattern for duplicate detection
            var signature = GetPatternSignature(pattern);

            // Check for duplicate patterns
            if (!string.IsNullOrEmpty(signature) && !seenPatternSignatures.Add(signature))
            {
                _diagnostics.ReportWarning(
                    pattern.Span,
                    DiagnosticCode.DuplicatePattern,
                    $"Duplicate pattern: this pattern was already handled above");
            }

            // Update state based on pattern type
            switch (pattern)
            {
                case WildcardPatternNode:
                    seenCatchAll = true;
                    break;

                case VariablePatternNode:
                case VarPatternNode:
                    seenCatchAll = true;
                    break;

                case LiteralPatternNode litPat:
                    var litValue = GetLiteralValue(litPat.Literal);
                    if (litValue != null && !seenLiterals.Add(litValue))
                    {
                        _diagnostics.ReportWarning(
                            pattern.Span,
                            DiagnosticCode.DuplicatePattern,
                            $"Duplicate literal pattern: '{litValue}' was already handled");
                    }
                    break;

                case ConstantPatternNode constPat:
                    var constValue = GetLiteralValue(constPat.Value);
                    if (constValue != null && !seenLiterals.Add(constValue))
                    {
                        _diagnostics.ReportWarning(
                            pattern.Span,
                            DiagnosticCode.DuplicatePattern,
                            $"Duplicate constant pattern: '{constValue}' was already handled");
                    }
                    break;
            }
        }
    }

    private string GetPatternSignature(PatternNode pattern)
    {
        return pattern switch
        {
            WildcardPatternNode => "_",
            VariablePatternNode => "var:_",
            VarPatternNode => "var:_",
            LiteralPatternNode lit => $"lit:{GetLiteralValue(lit.Literal)}",
            ConstantPatternNode c => $"const:{GetLiteralValue(c.Value)}",
            PositionalPatternNode pos => $"pos:{pos.TypeName}",
            PropertyPatternNode prop => $"prop:{prop.TypeName}",
            _ => ""
        };
    }

    private string? GetLiteralValue(ExpressionNode expr)
    {
        return expr switch
        {
            IntLiteralNode i => i.Value.ToString(),
            FloatLiteralNode f => f.Value.ToString(),
            BoolLiteralNode b => b.Value.ToString(),
            StringLiteralNode s => $"\"{s.Value}\"",
            _ => null
        };
    }

    /// <summary>
    /// Check if the match is exhaustive for the given target type.
    /// </summary>
    private void CheckTypeExhaustiveness(
        CalorType targetType,
        IReadOnlyList<MatchCaseNode> cases,
        Parsing.TextSpan matchSpan)
    {
        // Skip exhaustiveness check for error types
        if (targetType is ErrorType) return;

        // Get required patterns and check coverage
        var coverage = AnalyzeCoverage(targetType, cases);

        if (!coverage.IsExhaustive)
        {
            // Exhaustive match on known sum types (Bool/Union) is
            // mandatory per docs/design/calor-direction.md — non-exhaustive is an
            // error, regardless of whether the match is in statement or expression
            // position.
            var missingCases = string.Join(", ", coverage.MissingPatterns);

            _diagnostics.Report(
                matchSpan,
                DiagnosticCode.NonExhaustiveMatch,
                $"Match is not exhaustive. Missing cases: {missingCases}",
                DiagnosticSeverity.Error);
        }
    }

    private CoverageResult AnalyzeCoverage(CalorType targetType, IReadOnlyList<MatchCaseNode> cases)
    {
        // Check for catch-all patterns first (without guards)
        foreach (var matchCase in cases)
        {
            if (matchCase.Guard != null) continue;

            if (IsUnconditional(matchCase.Pattern)
                || targetType is not UnionType && matchCase.Pattern is VariablePatternNode)
            {
                return new CoverageResult(true, Array.Empty<string>());
            }
        }

        // Type-specific exhaustiveness checking
        return targetType switch
        {
            PrimitiveType pt when pt.Equals(PrimitiveType.Bool) => CheckBoolCoverage(cases),
            UnionType ut => CheckUnionCoverage(ut, cases),
            _ => new CoverageResult(true, Array.Empty<string>()) // Unknown types are considered exhaustive
        };
    }

    private CoverageResult CheckBoolCoverage(IReadOnlyList<MatchCaseNode> cases)
    {
        var hasTrue = false;
        var hasFalse = false;

        foreach (var matchCase in cases)
        {
            if (matchCase.Guard != null) continue;

            if (matchCase.Pattern is LiteralPatternNode lit && lit.Literal is BoolLiteralNode boolLit)
            {
                if (boolLit.Value) hasTrue = true;
                else hasFalse = true;
            }
            else if (matchCase.Pattern is ConstantPatternNode constPat && constPat.Value is BoolLiteralNode constBool)
            {
                if (constBool.Value) hasTrue = true;
                else hasFalse = true;
            }
        }

        var missing = new List<string>();
        if (!hasTrue) missing.Add("true");
        if (!hasFalse) missing.Add("false");

        return new CoverageResult(hasTrue && hasFalse, missing);
    }

    private CoverageResult CheckUnionCoverage(UnionType unionType, IReadOnlyList<MatchCaseNode> cases)
    {
        var coveredVariants = new HashSet<string>(StringComparer.Ordinal);
        var patterns = new Stack<PatternNode>();

        foreach (var matchCase in cases)
        {
            if (matchCase.Guard != null) continue;

            patterns.Push(matchCase.Pattern);
            while (patterns.TryPop(out var pattern))
            {
                if (pattern is WildcardPatternNode)
                    return new CoverageResult(true, Array.Empty<string>());

                if (pattern is OrPatternNode alternative)
                {
                    patterns.Push(alternative.Left);
                    patterns.Push(alternative.Right);
                    continue;
                }

                var variantName = pattern switch
                {
                    TypePatternNode typed => typed.TypeName,
                    PositionalPatternNode pos when pos.Patterns.All(IsUnconditional) => pos.TypeName,
                    PropertyPatternNode prop when prop.Matches.All(m => IsUnconditional(m.Pattern)) => prop.TypeName,
                    _ => null
                };
                if (variantName != null)
                    coveredVariants.Add(variantName);
            }
        }

        var missing = unionType.Variants
            .Where(v => !coveredVariants.Contains(v.Name))
            .Select(v => v.Name)
            .ToList();

        return new CoverageResult(missing.Count == 0, missing);
    }

    // The parser also represents dotted constants as VariablePatternNode.
    private static bool IsUnconditional(PatternNode pattern) =>
        pattern is WildcardPatternNode or VarPatternNode
        || pattern is VariablePatternNode variable && !variable.Name.Contains('.');

    private sealed class CoverageResult
    {
        public bool IsExhaustive { get; }
        public IReadOnlyList<string> MissingPatterns { get; }

        public CoverageResult(bool isExhaustive, IReadOnlyList<string> missingPatterns)
        {
            IsExhaustive = isExhaustive;
            MissingPatterns = missingPatterns;
        }
    }
}
