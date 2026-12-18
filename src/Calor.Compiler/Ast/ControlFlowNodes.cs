using Calor.Compiler.Parsing;

namespace Calor.Compiler.Ast;

public abstract class LoopStatementNode(TextSpan span) : StatementNode(span)
{
    public IReadOnlyList<InvariantNode> Invariants { get; init; } = [];
    public abstract IReadOnlyList<StatementNode> Body { get; }
}

/// <summary>
/// Represents a FOR loop.
/// §FOR[id=xxx][var=i][from=0][to=100][step=1]
/// </summary>
public sealed class ForStatementNode : LoopStatementNode
{
    public string Id { get; }
    public string VariableName { get; }
    public TextSpan VariableSpan { get; }
    public ExpressionNode From { get; }
    public ExpressionNode To { get; }
    public ExpressionNode? Step { get; }
    public ExpressionNode? Condition { get; }
    public StatementNode? Update { get; }
    public string VariableType { get; }
    public bool ReevaluatesCondition => Condition != null;
    public override IReadOnlyList<StatementNode> Body { get; }
    public AttributeCollection Attributes { get; }

    public ForStatementNode(
        TextSpan span,
        string id,
        string variableName,
        ExpressionNode from,
        ExpressionNode to,
        ExpressionNode? step,
        IReadOnlyList<StatementNode> body,
        AttributeCollection attributes,
        TextSpan? variableSpan = null,
        ExpressionNode? condition = null,
        StatementNode? update = null,
        string variableType = "int")
        : base(span)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        VariableName = variableName ?? throw new ArgumentNullException(nameof(variableName));
        VariableSpan = variableSpan ?? span;
        From = from ?? throw new ArgumentNullException(nameof(from));
        To = to ?? throw new ArgumentNullException(nameof(to));
        Step = step;
        if ((condition == null) != (update == null))
            throw new ArgumentException("A re-evaluated for loop requires both condition and update.");
        Condition = condition;
        Update = update;
        VariableType = variableType;
        Body = body ?? throw new ArgumentNullException(nameof(body));
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
    }


}

/// <summary>
/// Represents a WHILE loop.
/// §WHILE[id=xxx]
/// </summary>
public sealed class WhileStatementNode : LoopStatementNode
{
    public string Id { get; }
    public ExpressionNode Condition { get; }
    public override IReadOnlyList<StatementNode> Body { get; }
    public AttributeCollection Attributes { get; }

    public WhileStatementNode(
        TextSpan span,
        string id,
        ExpressionNode condition,
        IReadOnlyList<StatementNode> body,
        AttributeCollection attributes)
        : base(span)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Condition = condition ?? throw new ArgumentNullException(nameof(condition));
        Body = body ?? throw new ArgumentNullException(nameof(body));
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
    }


}

/// <summary>
/// Represents a DO-WHILE loop (body executes at least once).
/// §DO[id=xxx]...§/DO[id=xxx] condition
/// </summary>
public sealed class DoWhileStatementNode : LoopStatementNode
{
    public string Id { get; }
    public override IReadOnlyList<StatementNode> Body { get; }
    public ExpressionNode Condition { get; }
    public AttributeCollection Attributes { get; }

    public DoWhileStatementNode(
        TextSpan span,
        string id,
        IReadOnlyList<StatementNode> body,
        ExpressionNode condition,
        AttributeCollection attributes)
        : base(span)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Body = body ?? throw new ArgumentNullException(nameof(body));
        Condition = condition ?? throw new ArgumentNullException(nameof(condition));
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
    }


}

/// <summary>
/// Represents an IF statement with optional ELSEIF and ELSE branches.
/// §IF[id=xxx]
/// </summary>
public sealed class IfStatementNode : StatementNode
{
    public string Id { get; }
    public ExpressionNode Condition { get; }
    public IReadOnlyList<StatementNode> ThenBody { get; }
    public IReadOnlyList<ElseIfClauseNode> ElseIfClauses { get; }
    public IReadOnlyList<StatementNode>? ElseBody { get; }
    public AttributeCollection Attributes { get; }

    public IfStatementNode(
        TextSpan span,
        string id,
        ExpressionNode condition,
        IReadOnlyList<StatementNode> thenBody,
        IReadOnlyList<ElseIfClauseNode> elseIfClauses,
        IReadOnlyList<StatementNode>? elseBody,
        AttributeCollection attributes)
        : base(span)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Condition = condition ?? throw new ArgumentNullException(nameof(condition));
        ThenBody = thenBody ?? throw new ArgumentNullException(nameof(thenBody));
        ElseIfClauses = elseIfClauses ?? throw new ArgumentNullException(nameof(elseIfClauses));
        ElseBody = elseBody;
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
    }

    internal ReturnStatementNode? GetCanonicalLiteralReturn(string? returnType)
    {
        if (ElseIfClauses.Count != 0
            || ThenBody is not [ReturnStatementNode { Expression: { } whenTrue }]
            || ElseBody is not [ReturnStatementNode { Expression: { } whenFalse }])
            return null;

        // Matching literal types avoid conditional common-type inference changing
        // a branch's conversion, boxing, overload selection or evaluation.
        var sameType = (whenTrue, whenFalse) switch
        {
            (IntLiteralNode left, IntLiteralNode right) =>
                left.Width == right.Width && left.Signedness == right.Signedness,
            (FloatLiteralNode left, FloatLiteralNode right) =>
                left.IsSingle == right.IsSingle && left.IsDecimal == right.IsDecimal,
            (DecimalLiteralNode, DecimalLiteralNode) => true,
            (StringLiteralNode { IsUtf8: false, IsMultiline: false },
                StringLiteralNode { IsUtf8: false, IsMultiline: false }) => true,
            (BoolLiteralNode, BoolLiteralNode) => true,
            _ => false
        };
        var literalType = whenTrue switch
        {
            IntLiteralNode literal => literal.IsUnsigned
                ? literal.IsLong ? "ulong" : "uint"
                : literal.IsLong ? "long" : "int",
            FloatLiteralNode literal => literal.IsDecimal ? "decimal" : literal.IsSingle ? "float" : "double",
            DecimalLiteralNode => "decimal",
            BoolLiteralNode => "bool",
            StringLiteralNode => "string",
            _ => null
        };
        var target = returnType == null ? null : Migration.TypeMapper.ToSurfaceType(returnType);
        return sameType && target != null && (target == literalType || target == "object")
            ? new ReturnStatementNode(Span,
                new ConditionalExpressionNode(Span, Condition, whenTrue, whenFalse))
            : null;
    }

    internal static IReadOnlyDictionary<IfStatementNode, ReturnStatementNode> GetCanonicalLiteralReturns(ModuleNode module)
    {
        var result = new Dictionary<IfStatementNode, ReturnStatementNode>();
        var pending = new Stack<(AstNode Node, string? ReturnType)>();
        pending.Push((module, null));
        while (pending.TryPop(out var frame))
        {
            var returnType = frame.Node switch
            {
                FunctionNode function => function.Output?.TypeName,
                MethodNode method => method.Output?.TypeName,
                OperatorOverloadNode op => op.Output?.TypeName,
                ExpressionNode => null,
                _ => frame.ReturnType
            };
            if (frame.Node is IfStatementNode branch
                && branch.GetCanonicalLiteralReturn(returnType) is { } canonical)
                result.Add(branch, canonical);
            foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(frame.Node))
                pending.Push((child, returnType));
        }
        return result;
    }

    /// <summary>
    /// #1622: if/else-if chains whose every condition compares one parameter or local
    /// (a plain name, no member access or call) with <c>==</c> against a distinct constant
    /// of that name's declared integral, char, string or module enum type, with at least
    /// three conditions. A <c>match</c> states the same choice in fewer tokens. This is
    /// report-only: a statement match lowers to a C# <c>switch</c>, so generated C# differs,
    /// and chains whose bodies contain a loop <c>break</c> (which would bind to the switch)
    /// are skipped.
    /// </summary>
    internal static IReadOnlyList<(IfStatementNode Chain, string Name)> GetMatchCandidateChains(ModuleNode module)
    {
        var enums = new HashSet<string>(StringComparer.Ordinal);
        var all = new Stack<AstNode>();
        all.Push(module);
        while (all.TryPop(out var node))
        {
            if (node is EnumDefinitionNode enumNode)
                enums.Add(enumNode.Name);
            foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(node))
                all.Push(child);
        }

        var result = new List<(IfStatementNode, string)>();
        var pending = new Stack<(AstNode Node, IReadOnlyDictionary<string, string?> Locals)>();
        pending.Push((module, new Dictionary<string, string?>()));
        while (pending.TryPop(out var frame))
        {
            var locals = frame.Node is FunctionNode or MethodNode or ConstructorNode
                or OperatorOverloadNode or IndexerNode
                ? CollectDeclaredTypes(frame.Node)
                : frame.Locals;
            if (frame.Node is IfStatementNode chain
                && chain.GetMatchScrutinee(locals, enums) is { } name)
                result.Add((chain, name));
            foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(frame.Node))
                pending.Push((child, locals));
        }
        return result;
    }

    private string? GetMatchScrutinee(IReadOnlyDictionary<string, string?> locals, IReadOnlySet<string> enums)
    {
        if (ElseIfClauses.Count < 2)
            return null;
        string? name = null;
        string? family = null;
        var constants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var condition in ElseIfClauses.Select(clause => clause.Condition).Prepend(Condition))
        {
            if (condition is not BinaryOperationNode { Operator: BinaryOperator.Equal } comparison)
                return null;
            var (reference, constant) = comparison.Left is ReferenceNode left
                ? (left, comparison.Right)
                : (comparison.Right as ReferenceNode, comparison.Left);
            if (reference is null || reference.IsVerbatim || reference.IsNullLiteral
                || reference.Name.Contains('.') || (name != null && reference.Name != name)
                || !locals.TryGetValue(reference.Name, out var declared) || declared == null)
                return null;
            var type = Migration.TypeMapper.ToSurfaceType(declared).TrimEnd('?');
            var (kind, key) = constant switch
            {
                IntLiteralNode literal => ("integral", literal.IsUnsigned
                    ? literal.UnsignedValue.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : literal.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                CharOperationNode { Operation: CharOp.CharLiteral, Arguments: [StringLiteralNode text] } =>
                    ("char", text.Value),
                StringLiteralNode { IsUtf8: false } text => ("string", text.Value),
                ReferenceNode { IsVerbatim: false } member when member.Name.LastIndexOf('.') is var dot and > 0
                    && enums.Contains(member.Name[..dot]) => (member.Name[..dot], member.Name[(dot + 1)..]),
                FieldAccessNode { Target: ReferenceNode { IsVerbatim: false } owner } member
                    when enums.Contains(owner.Name) => (owner.Name, member.FieldName),
                _ => (null, null)
            };
            var typeFamily = type switch
            {
                "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong" => "integral",
                "char" or "string" => type,
                _ => enums.Contains(type) ? type : null
            };
            if (kind == null || kind != typeFamily || (family != null && family != kind)
                || !constants.Add(key!))
                return null;
            name = reference.Name;
            family = kind;
        }

        var bodies = ElseIfClauses.Select(clause => clause.Body).Prepend(ThenBody);
        if (ElseBody != null)
            bodies = bodies.Append(ElseBody);
        return bodies.SelectMany(body => body).Any(ContainsLoopBreak) ? null : name;
    }

    private static bool ContainsLoopBreak(AstNode node) => node switch
    {
        BreakStatementNode => true,
        WhileStatementNode or DoWhileStatementNode or ForStatementNode or ForeachStatementNode
            or DictionaryForeachNode or LambdaExpressionNode => false,
        _ => Analysis.RecursiveAstWalker.GetAllChildren(node).Any(ContainsLoopBreak)
    };

    private static Dictionary<string, string?> CollectDeclaredTypes(AstNode root)
    {
        // Any second declaration of a name, or one without a declared type, makes it unknown.
        var types = new Dictionary<string, string?>(StringComparer.Ordinal);
        var pending = new Stack<AstNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            var (name, type) = node switch
            {
                ParameterNode parameter => (parameter.Name, parameter.TypeName),
                BindStatementNode bind => (bind.Name, bind.TypeName),
                LambdaParameterNode parameter => (parameter.Name, null),
                ForeachStatementNode loop => (loop.VariableName, null),
                ForStatementNode loop => (loop.VariableName, loop.VariableType),
                _ => ((string?)null, (string?)null)
            };
            if (name != null)
                types[name] = types.ContainsKey(name) ? null : type;
            foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(node))
                if (node == root || child is not (FunctionNode or MethodNode or ConstructorNode
                        or OperatorOverloadNode or IndexerNode))
                    pending.Push(child);
        }
        return types;
    }


}

/// <summary>
/// Represents an ELSEIF clause within an IF statement.
/// §ELSEIF
/// </summary>
public sealed class ElseIfClauseNode : AstNode
{
    public ExpressionNode Condition { get; }
    public IReadOnlyList<StatementNode> Body { get; }

    public ElseIfClauseNode(
        TextSpan span,
        ExpressionNode condition,
        IReadOnlyList<StatementNode> body)
        : base(span)
    {
        Condition = condition ?? throw new ArgumentNullException(nameof(condition));
        Body = body ?? throw new ArgumentNullException(nameof(body));
    }


}

/// <summary>
/// Represents a variable binding/declaration.
/// §BIND[name=x][type=INT] expression
/// </summary>
public sealed class BindStatementNode : StatementNode
{
    public string Name { get; }
    public TextSpan IdentifierSpan { get; }
    public string? TypeName { get; }
    public TextSpan TypeNameSpan { get; }
    public bool IsMutable { get; }
    public ExpressionNode? Initializer { get; }
    public AttributeCollection Attributes { get; }

    /// <summary>
    /// #1550: the declaration is a statement-form collection (<c>§LIST{xs:i32}</c>,
    /// <c>§ARR</c>, <c>§DICT</c>, <c>§SET</c>) rather than a <c>§B</c>. That form has no
    /// mutability marker, so it is not an immutable binding and may be reassigned.
    /// </summary>
    public bool IsCollectionStatementForm { get; init; }

    /// <summary>
    /// Optional effect row annotating the bound type, written same-line-adjacent to
    /// the header group: <c>§B{f:Func&lt;i32,i32&gt;} §E{cw} &lt;init&gt;</c>.
    /// Position 7 of docs/design/effect-rows-in-the-type-system.md §3.3. A <c>§E</c>
    /// on a later line is Calor0405 — the statement loop has no <c>§E</c> arm.
    /// </summary>
    public EffectsNode? Row { get; }

    public BindStatementNode(
        TextSpan span,
        string name,
        string? typeName,
        bool isMutable,
        ExpressionNode? initializer,
        AttributeCollection attributes,
        TextSpan? identifierSpan = null,
        TextSpan? typeNameSpan = null,
        EffectsNode? row = null)
        : base(span)
    {
        Row = row;
        Name = name ?? throw new ArgumentNullException(nameof(name));
        IdentifierSpan = identifierSpan ?? span;
        TypeName = typeName;
        TypeNameSpan = typeNameSpan ?? TextSpan.Empty;
        IsMutable = isMutable;
        Initializer = initializer;
        Attributes = attributes ?? throw new ArgumentNullException(nameof(attributes));
    }


}

/// <summary>
/// Represents a binary operation.
/// §OP[kind=ADD] left right
/// </summary>
public sealed class BinaryOperationNode : ExpressionNode
{
    public BinaryOperator Operator { get; }
    public ExpressionNode Left { get; }
    public ExpressionNode Right { get; }

    public BinaryOperationNode(
        TextSpan span,
        BinaryOperator op,
        ExpressionNode left,
        ExpressionNode right)
        : base(span)
    {
        Operator = op;
        Left = left ?? throw new ArgumentNullException(nameof(left));
        Right = right ?? throw new ArgumentNullException(nameof(right));
    }


}

/// <summary>
/// Binary operators supported by Calor.
/// </summary>
public enum BinaryOperator
{
    // Arithmetic
    Add,        // +
    Subtract,   // -
    Multiply,   // *
    Divide,     // /
    Modulo,     // %
    Power,      // **

    // Comparison
    Equal,          // ==
    NotEqual,       // !=
    LessThan,       // <
    LessOrEqual,    // <=
    GreaterThan,    // >
    GreaterOrEqual, // >=

    // Logical
    And,    // &&
    Or,     // ||

    // Bitwise
    BitwiseAnd,     // &
    BitwiseOr,      // |
    BitwiseXor,     // ^
    LeftShift,      // <<
    RightShift,     // >>
}

/// <summary>
/// Helper methods for BinaryOperator.
/// </summary>
/// <summary>
/// Represents a continue statement to skip to next iteration of a loop.
/// §CONTINUE
/// </summary>
public sealed class ContinueStatementNode : StatementNode
{
    public ContinueStatementNode(TextSpan span) : base(span) { }


}

/// <summary>
/// Represents a break statement to exit a loop.
/// §BREAK
/// </summary>
public sealed class BreakStatementNode : StatementNode
{
    public BreakStatementNode(TextSpan span) : base(span) { }


}

/// <summary>
/// Represents a goto statement to jump to a label, case, or default.
/// §GOTO{labelName}       — goto label;
/// §GOTO{CASE:expression} — goto case expression;
/// §GOTO{DEFAULT}         — goto default;
/// </summary>
public sealed class GotoStatementNode : StatementNode
{
    public string Label { get; }
    public ExpressionNode? CaseLabel { get; init; }
    public bool IsDefault { get; init; }
    public GotoStatementNode(TextSpan span, string label) : base(span) { Label = label; }


}

/// <summary>
/// Represents a label definition.
/// §LABEL{labelName}
/// </summary>
public sealed class LabelStatementNode : StatementNode
{
    public string Label { get; }
    public LabelStatementNode(TextSpan span, string label) : base(span) { Label = label; }


}

/// <summary>
/// Represents a yield return statement.
/// §YIELD expression
/// </summary>
public sealed class YieldReturnStatementNode : StatementNode
{
    public ExpressionNode? Expression { get; }

    public YieldReturnStatementNode(TextSpan span, ExpressionNode? expression)
        : base(span)
    {
        Expression = expression;
    }


}

/// <summary>
/// Represents a yield break statement.
/// §YBRK
/// </summary>
public sealed class YieldBreakStatementNode : StatementNode
{
    public YieldBreakStatementNode(TextSpan span) : base(span) { }


}

public static class BinaryOperatorExtensions
{
    public static BinaryOperator? FromString(string? value)
    {
        return value switch
        {
            "+" => BinaryOperator.Add,
            "-" => BinaryOperator.Subtract,
            "*" => BinaryOperator.Multiply,
            "/" => BinaryOperator.Divide,
            "%" => BinaryOperator.Modulo,
            "**" => BinaryOperator.Power,
            "==" => BinaryOperator.Equal,
            "!=" => BinaryOperator.NotEqual,
            "<" => BinaryOperator.LessThan,
            "<=" => BinaryOperator.LessOrEqual,
            ">" => BinaryOperator.GreaterThan,
            ">=" => BinaryOperator.GreaterOrEqual,
            "&&" => BinaryOperator.And,
            "||" => BinaryOperator.Or,
            "&" => BinaryOperator.BitwiseAnd,
            "|" => BinaryOperator.BitwiseOr,
            "^" => BinaryOperator.BitwiseXor,
            "<<" => BinaryOperator.LeftShift,
            ">>" => BinaryOperator.RightShift,
            _ => null
        };
    }

    public static string ToCSharpOperator(this BinaryOperator op)
    {
        return op switch
        {
            BinaryOperator.Add => "+",
            BinaryOperator.Subtract => "-",
            BinaryOperator.Multiply => "*",
            BinaryOperator.Divide => "/",
            BinaryOperator.Modulo => "%",
            BinaryOperator.Power => "**", // Will need Math.Pow in emitter
            BinaryOperator.Equal => "==",
            BinaryOperator.NotEqual => "!=",
            BinaryOperator.LessThan => "<",
            BinaryOperator.LessOrEqual => "<=",
            BinaryOperator.GreaterThan => ">",
            BinaryOperator.GreaterOrEqual => ">=",
            BinaryOperator.And => "&&",
            BinaryOperator.Or => "||",
            BinaryOperator.BitwiseAnd => "&",
            BinaryOperator.BitwiseOr => "|",
            BinaryOperator.BitwiseXor => "^",
            BinaryOperator.LeftShift => "<<",
            BinaryOperator.RightShift => ">>",
            _ => throw new ArgumentOutOfRangeException(nameof(op))
        };
    }
}
