using Calor.Compiler.Analysis.ContractInference;
using Calor.Compiler.Analysis.Dataflow;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Diagnostics;

namespace Calor.Compiler.Analysis.BugPatterns.Patterns;

/// <summary>
/// Detects operations on unconstrained parameters and suggests missing preconditions.
/// For example, division by a parameter without a <c>requires param != 0</c> contract.
/// </summary>
public sealed class PreconditionSuggester : IBugPatternChecker
{
    private readonly BugPatternOptions _options;

    public string Name => "MISSING_PRECONDITION";

    public PreconditionSuggester(BugPatternOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public void Check(BoundFunction function, DiagnosticBag diagnostics)
    {
        var parameterIds = function.Symbol.Parameters
            .Where(parameter => !parameter.Id.IsNone)
            .Select(parameter => parameter.Id)
            .ToHashSet();
        if (parameterIds.Count == 0)
            return;

        // Get guarded params for this function
        HashSet<string>? guardedParams = null;
        _options.PreconditionGuardedParams?.TryGetValue(function.Symbol.Name, out guardedParams);
        IReadOnlySet<SymbolId>? guardedParameterIds = null;
        _options.PreconditionGuardedParameterIds?.TryGetValue(
            function.SymbolId,
            out guardedParameterIds);

        foreach (var stmt in function.Body)
        {
            CheckStatement(
                stmt,
                parameterIds,
                guardedParameterIds,
                guardedParams,
                diagnostics,
                function);
        }
    }

    private void CheckStatement(
        BoundStatement stmt,
        HashSet<SymbolId> parameterIds,
        IReadOnlySet<SymbolId>? guardedParameterIds,
        HashSet<string>? guardedParams,
        DiagnosticBag diagnostics,
        BoundFunction function)
    {
        switch (stmt)
        {
            case BoundBindStatement bind:
                if (bind.Initializer != null)
                    CheckExpression(bind.Initializer, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundReturnStatement ret:
                if (ret.Expression != null)
                    CheckExpression(ret.Expression, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundCallStatement call:
                foreach (var arg in call.Arguments)
                    CheckExpression(arg, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundIfStatement ifStmt:
                CheckExpression(ifStmt.Condition, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                foreach (var s in ifStmt.ThenBody)
                    CheckStatement(s, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                foreach (var elseIf in ifStmt.ElseIfClauses)
                {
                    CheckExpression(elseIf.Condition, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                    foreach (var s in elseIf.Body)
                        CheckStatement(s, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                }
                if (ifStmt.ElseBody != null)
                    foreach (var s in ifStmt.ElseBody)
                        CheckStatement(s, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundWhileStatement whileStmt:
                CheckExpression(whileStmt.Condition, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                foreach (var s in whileStmt.Body)
                    CheckStatement(s, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundForStatement forStmt:
                CheckExpression(forStmt.From, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                CheckExpression(forStmt.To, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                if (forStmt.Step != null)
                    CheckExpression(forStmt.Step, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                foreach (var s in forStmt.Body)
                    CheckStatement(s, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundAssignmentStatement assign:
                CheckExpression(assign.Target, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                CheckExpression(assign.Value, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundCompoundAssignment compound:
                CheckExpression(compound.Target, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                CheckExpression(compound.Value, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundForeachStatement forEach:
                CheckExpression(forEach.Collection, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                foreach (var s in forEach.Body)
                    CheckStatement(s, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundDoWhileStatement doWhile:
                CheckExpression(doWhile.Condition, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                foreach (var s in doWhile.Body)
                    CheckStatement(s, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundUsingStatement usingStmt:
                CheckExpression(usingStmt.ResourceExpression, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                foreach (var s in usingStmt.Body)
                    CheckStatement(s, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundExpressionStatement exprStmt:
                CheckExpression(exprStmt.Expression, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            case BoundThrowStatement throwStmt:
                if (throwStmt.Expression != null)
                    CheckExpression(throwStmt.Expression, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;

            default:
                foreach (var expression in BoundNodeHelpers.GetImmediateExpressions(stmt))
                    CheckExpression(expression, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                foreach (var statement in BoundNodeHelpers.GetImmediateStatements(stmt))
                    CheckStatement(statement, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
                break;
        }
    }

    private void CheckExpression(
        BoundExpression expr,
        HashSet<SymbolId> parameterIds,
        IReadOnlySet<SymbolId>? guardedParameterIds,
        HashSet<string>? guardedParams,
        DiagnosticBag diagnostics,
        BoundFunction function)
    {
        if (expr is BoundBinaryExpression divisionExpr
            && divisionExpr.Operator is BinaryOperator.Divide or BinaryOperator.Modulo)
        {
            var divisor = BoundNodeHelpers.GetDivisor(divisionExpr);
            if (divisor is BoundVariableExpression varExpr
                && parameterIds.Contains(varExpr.Variable.Id))
            {
                var paramName = varExpr.Variable.Name;

                // Skip if already guarded by a precondition
                if (guardedParameterIds?.Contains(varExpr.Variable.Id) == true
                    || (_options.PreconditionGuardedParameterIds == null
                        && guardedParams?.Contains(paramName) == true))
                    return;

                // Suggestions are not verified bugs — suppress by default
                if (_options.ReportOnlyVerified)
                    return;

                // #1618: a parameter precondition is an inline refinement on that parameter.
                var clause = $"{paramName} | (# != 0)";
                var fix = new SuggestedFix(
                    $"Add refinement: {clause}",
                    ContractFixEdit.Refine(varExpr.Variable, "# != 0"));

                diagnostics.ReportWarningWithFix(
                    divisionExpr.Span,
                    DiagnosticCode.MissingPrecondition,
                    $"Division by '{paramName}' without precondition; consider the refinement {clause}",
                    fix);
            }
        }

        // #909: a deferred child (the fallback of ??, a conditional branch) runs only on some
        // paths, so a function-level refinement would be stronger than the code requires.
        var deferred = BoundChildren.DeferredOf(expr).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var child in BoundNodeHelpers.GetChildExpressions(expr))
        {
            if (deferred.Contains(child))
                continue;
            CheckExpression(child, parameterIds, guardedParameterIds, guardedParams, diagnostics, function);
        }
    }
}
