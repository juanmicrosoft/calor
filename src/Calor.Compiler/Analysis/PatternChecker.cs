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
    private readonly IReadOnlyDictionary<AstNode, CalorType>? _matchTargetTypes;

    /// <param name="diagnostics">Receives Calor0500, Calor0501 and Calor0502.</param>
    /// <param name="typeEnv">Fallback variable types for a match the type checker did not see.</param>
    /// <param name="matchTargetTypes">
    /// The target type of each match statement and match expression, as the type checker
    /// resolved it (<see cref="TypeChecker.MatchTargetTypes"/>). Without it only a literal
    /// target, or a variable defined in <paramref name="typeEnv"/>, has a known type.
    /// </param>
    public PatternChecker(
        DiagnosticBag diagnostics,
        TypeEnvironment? typeEnv = null,
        IReadOnlyDictionary<AstNode, CalorType>? matchTargetTypes = null)
    {
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _typeEnv = typeEnv ?? new TypeEnvironment();
        _matchTargetTypes = matchTargetTypes;
    }

    /// <summary>
    /// Severity of <see cref="DiagnosticCode.NonExhaustiveMatch"/> for a target whose type
    /// comes from the type checker or the type environment. The compile pipeline reports a
    /// warning: a program that compiled before the check could see a variable's type must
    /// keep compiling (#1800, docs/design/0.32-breaking-window.md). A match over a declared
    /// union that the binder recorded is always an error.
    /// </summary>
    public DiagnosticSeverity NonExhaustiveSeverity { get; init; } = DiagnosticSeverity.Error;

    /// <summary>
    /// Check every match statement and match expression in a module: in functions, class
    /// members and lambdas, and wherever an expression can appear.
    /// </summary>
    public void Check(ModuleNode module)
    {
        if (!module.Items.Any(item => item is UnionTypeDefinitionNode))
        {
            CheckMatches(module, unionMatches: null);
            return;
        }
        var binder = new Binder(new DiagnosticBag());
        binder.Bind(module);
        Check(module, binder.UnionMatches);
    }

    internal void Check(ModuleNode module, IReadOnlyDictionary<AstNode, UnionTypeDefinitionNode> unionMatches)
        => CheckMatches(module, unionMatches);

    private void CheckMatches(
        ModuleNode module,
        IReadOnlyDictionary<AstNode, UnionTypeDefinitionNode>? unionMatches)
    {
        // An explicit stack, visited in source order: patterns nest deeply in converted code.
        var checkedMatches = new HashSet<AstNode>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<AstNode>();
        pending.Push(module);
        var children = new List<AstNode>();
        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case MatchStatementNode match when checkedMatches.Add(match):
                    CheckMatchExhaustiveness(match, match.Target, match.Cases, match.Span, unionMatches);
                    break;
                case MatchExpressionNode match when checkedMatches.Add(match):
                    CheckMatchExhaustiveness(match, match.Target, match.Cases, match.Span, unionMatches);
                    break;
            }

            children.Clear();
            children.AddRange(RecursiveAstWalker.GetAllChildren(node));
            for (var i = children.Count - 1; i >= 0; i--)
                pending.Push(children[i]);
        }

        if (unionMatches == null) return;

        // A union match the walk did not reach still gets its union verdict.
        foreach (var (match, declaration) in unionMatches)
        {
            if (checkedMatches.Contains(match)) continue;
            var cases = match switch
            {
                MatchStatementNode statement => statement.Cases,
                MatchExpressionNode expression => expression.Cases,
                _ => throw new InvalidOperationException("Expected a match node.")
            };
            CheckTypeExhaustiveness(
                UnionType.FromDeclaration(declaration), cases, match.Span, DiagnosticSeverity.Error);
        }
    }

    /// <summary>
    /// Check a match for unreachable patterns and for exhaustiveness. A non-exhaustive match
    /// over a known sum type emits <see cref="DiagnosticCode.NonExhaustiveMatch"/>.
    /// </summary>
    private void CheckMatchExhaustiveness(
        AstNode match,
        ExpressionNode target,
        IReadOnlyList<MatchCaseNode> cases,
        Parsing.TextSpan matchSpan,
        IReadOnlyDictionary<AstNode, UnionTypeDefinitionNode>? unionMatches)
    {
        // Patterns after a catch-all, and repeated patterns.
        CheckUnreachablePatterns(cases);

        // The binder resolves a union target in its scope, so its record decides.
        if (unionMatches != null && unionMatches.TryGetValue(match, out var declaration))
        {
            CheckTypeExhaustiveness(
                UnionType.FromDeclaration(declaration), cases, matchSpan, DiagnosticSeverity.Error);
            return;
        }

        var targetType = InferTargetType(match, target);

        // The type checker names types without the binder's scopes. When the binder ran
        // and did not record this match, a union-typed target has no verdict.
        if (unionMatches != null && targetType is UnionType) return;

        CheckTypeExhaustiveness(targetType, cases, matchSpan, NonExhaustiveSeverity);
    }

    private CalorType InferTargetType(AstNode match, ExpressionNode target)
    {
        if (_matchTargetTypes != null && _matchTargetTypes.TryGetValue(match, out var resolved))
            return resolved;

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
        var seenPatternSignatures = new HashSet<string>(StringComparer.Ordinal);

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

            // A pattern the checker cannot identify has no signature and is never a duplicate.
            var signature = GetPatternSignature(pattern);
            if (signature != null && !seenPatternSignatures.Add(signature))
            {
                _diagnostics.ReportWarning(
                    pattern.Span,
                    DiagnosticCode.DuplicatePattern,
                    "Duplicate pattern: this pattern was already handled above");
            }

            if (IsUnconditional(pattern))
                seenCatchAll = true;
        }
    }

    /// <summary>
    /// A bare identifier binds the value and matches everything. A dotted name
    /// (<c>Signal.Red</c>) is a constant: the parser keeps it as a
    /// <see cref="VariablePatternNode"/>, and the binder and the emitter read it by the dot too.
    /// </summary>
    private static bool IsMemberConstant(VariablePatternNode pattern)
        => pattern.Name.Contains('.', StringComparison.Ordinal);

    /// <summary>A pattern that matches every value: <c>_</c>, <c>var x</c> or a bare identifier.</summary>
    private static bool IsUnconditional(PatternNode pattern)
        => pattern switch
        {
            WildcardPatternNode or VarPatternNode => true,
            VariablePatternNode variable => !IsMemberConstant(variable),
            _ => false
        };

    /// <summary>
    /// A key that is equal for two patterns only when they match the same values, or null
    /// when the checker does not model the pattern.
    /// </summary>
    private static string? GetPatternSignature(PatternNode pattern)
    {
        switch (pattern)
        {
            case WildcardPatternNode:
                return "_";
            case VarPatternNode:
                return "var:_";
            case VariablePatternNode variable:
                return IsMemberConstant(variable) ? $"const:reference:{variable.Name}" : "var:_";
            case LiteralPatternNode literal:
                return GetConstantSignature(literal.Literal);
            case ConstantPatternNode constant:
                return GetConstantSignature(constant.Value);
            case PositionalPatternNode positional:
                var parts = new List<string>(positional.Patterns.Count);
                foreach (var sub in positional.Patterns)
                {
                    if (GetPatternSignature(sub) is not { } part) return null;
                    parts.Add(part);
                }
                return $"pos:{positional.TypeName}({string.Join(",", parts)})";
            case PropertyPatternNode property:
                var members = new List<string>(property.Matches.Count);
                foreach (var member in property.Matches)
                {
                    if (GetPatternSignature(member.Pattern) is not { } part) return null;
                    members.Add($"{member.PropertyName}:{part}");
                }
                return $"prop:{property.TypeName}{{{string.Join(",", members)}}}";
            default:
                return null;
        }
    }

    private static string? GetConstantSignature(ExpressionNode value)
        => TypeChecker.GetCaseKey(value) is { } key ? $"const:{key}" : null;

    /// <summary>
    /// Check if the match is exhaustive for the given target type.
    /// </summary>
    private void CheckTypeExhaustiveness(
        CalorType targetType,
        IReadOnlyList<MatchCaseNode> cases,
        Parsing.TextSpan matchSpan,
        DiagnosticSeverity severity)
    {
        // Skip exhaustiveness check for error types
        if (targetType is ErrorType) return;

        // Get required patterns and check coverage
        var coverage = AnalyzeCoverage(targetType, cases);

        if (!coverage.IsExhaustive)
        {
            // Exhaustive match on known sum types (Bool/Union) is mandatory per
            // docs/design/calor-direction.md, in statement and in expression position.
            // The caller chooses the severity (see NonExhaustiveSeverity).
            var missingCases = string.Join(", ", coverage.MissingPatterns);

            _diagnostics.Report(
                matchSpan,
                DiagnosticCode.NonExhaustiveMatch,
                $"Match is not exhaustive. Missing cases: {missingCases}",
                severity);
        }
    }

    private CoverageResult AnalyzeCoverage(CalorType targetType, IReadOnlyList<MatchCaseNode> cases)
    {
        // Check for catch-all patterns first (without guards)
        foreach (var matchCase in cases)
        {
            if (matchCase.Guard != null) continue;

            if (IsUnconditional(matchCase.Pattern))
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

    private static CoverageResult CheckBoolCoverage(IReadOnlyList<MatchCaseNode> cases)
    {
        var hasTrue = false;
        var hasFalse = false;

        foreach (var matchCase in cases)
        {
            if (matchCase.Guard != null) continue;

            // A case this check does not model (a type test, a negation, a named constant)
            // may cover either value: no verdict.
            if (!TryAddBoolCoverage(matchCase.Pattern, ref hasTrue, ref hasFalse))
                return new CoverageResult(true, Array.Empty<string>());
        }

        var missing = new List<string>();
        if (!hasTrue) missing.Add("true");
        if (!hasFalse) missing.Add("false");

        return new CoverageResult(hasTrue && hasFalse, missing);
    }

    private static bool TryAddBoolCoverage(PatternNode pattern, ref bool hasTrue, ref bool hasFalse)
    {
        switch (pattern)
        {
            case LiteralPatternNode { Literal: BoolLiteralNode literal }:
                if (literal.Value) hasTrue = true;
                else hasFalse = true;
                return true;
            case ConstantPatternNode { Value: BoolLiteralNode constant }:
                if (constant.Value) hasTrue = true;
                else hasFalse = true;
                return true;
            case OrPatternNode or:
                return TryAddBoolCoverage(or.Left, ref hasTrue, ref hasFalse)
                    && TryAddBoolCoverage(or.Right, ref hasTrue, ref hasFalse);
            default:
                return false;
        }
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
