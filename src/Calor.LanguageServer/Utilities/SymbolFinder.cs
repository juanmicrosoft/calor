using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Parsing;

namespace Calor.LanguageServer.Utilities;

/// <summary>
/// Result of a symbol lookup at a position.
/// </summary>
public sealed class SymbolLookupResult
{
    public string Name { get; }
    public string Kind { get; }
    public string? Type { get; }
    public TextSpan Span { get; }
    public TextSpan? DefinitionSpan { get; }
    public AstNode? Node { get; }
    public SymbolId? SymbolId { get; }

    /// <summary>
    /// For member access (e.g., person.name), this contains the type name of the target (e.g., "Person").
    /// Used for cross-file definition lookup.
    /// </summary>
    public string? ContainingTypeName { get; }

    public SymbolLookupResult(
        string name,
        string kind,
        string? type,
        TextSpan span,
        TextSpan? definitionSpan = null,
        AstNode? node = null,
        string? containingTypeName = null,
        SymbolId? symbolId = null)
    {
        Name = name;
        Kind = kind;
        Type = type;
        Span = span;
        DefinitionSpan = definitionSpan;
        Node = node;
        ContainingTypeName = containingTypeName;
        SymbolId = symbolId;
    }
}

/// <summary>
/// Finds symbols at positions and their definitions.
/// </summary>
public static class SymbolFinder
{
    /// <summary>
    /// Find the symbol at a given position in the AST.
    /// Uses a combination of source text analysis and AST traversal.
    /// </summary>
    public static SymbolLookupResult? FindSymbolAtPosition(
        ModuleNode ast,
        int line,
        int column,
        string source,
        BoundModule? boundModule = null,
        IReadOnlyList<IndexedTypeReference>? typeReferences = null)
    {
        var offset = GetOffset(source, line, column);
        if (boundModule != null)
        {
            typeReferences ??= TypeReferenceIndex.Build(ast, boundModule, source);
            var typeReference = typeReferences
                .Where(reference => reference.Span.Contains(offset))
                .OrderBy(reference => reference.Span.Length)
                .FirstOrDefault();
            if (!typeReference.SymbolId.IsNone
                && boundModule.SymbolsById.TryGetValue(typeReference.SymbolId, out var symbol)
                && symbol is TypeSymbol typeSymbol)
            {
                return new SymbolLookupResult(
                    typeSymbol.Name,
                    "type",
                    typeSymbol.QualifiedName,
                    typeReference.Span,
                    typeSymbol.DeclarationSpan,
                    symbolId: typeSymbol.Id);
            }
        }

        var result = FindSymbolAtPositionCore(ast, line, column, source);
        if (result == null || boundModule == null)
            return result;

        var symbolId = FindBoundSymbolId(boundModule, result, offset);
        return symbolId == null
            ? result
            : new SymbolLookupResult(
                result.Name,
                result.Kind,
                result.Type,
                result.Span,
                result.DefinitionSpan,
                result.Node,
                result.ContainingTypeName,
                symbolId);
    }

    private static SymbolLookupResult? FindSymbolAtPositionCore(
        ModuleNode ast,
        int line,
        int column,
        string source)
    {
        var offset = GetOffset(source, line, column);

        // Try the enhanced visitor-based lookup first for better coverage
        var visitor = new SymbolFinderVisitor(offset, source);
        var visitorResult = visitor.FindSymbol(ast);
        if (visitorResult != null)
        {
            return visitorResult;
        }

        // Fall back to the original approach for cases the visitor doesn't handle
        // Check for literals first (before identifier extraction)
        var literalResult = FindLiteralOrKeywordAtPosition(source, offset, line, ast);
        if (literalResult != null)
        {
            return literalResult;
        }

        // Extract the identifier at the cursor position
        var identifier = ExtractIdentifierAtOffset(source, offset);

        if (string.IsNullOrEmpty(identifier))
        {
            return null;
        }

        // Find the context (which function/class/method we're in based on line)
        var context = FindContextAtLine(ast, line);

        // Search for the identifier in the context
        return FindIdentifierInContext(identifier, context, ast, line, source);
    }

    public static FunctionSymbol? FindResolvedCall(
        BoundModule? boundModule,
        int offset,
        string? target = null)
    {
        return FindBoundCallAtOffset(boundModule, offset, target) switch
        {
            BoundCallExpression expression => expression.ResolvedSymbol,
            BoundCallStatement statement => statement.ResolvedSymbol,
            BoundNewExpression creation => creation.ResolvedConstructor,
            _ => null,
        };
    }

    public static BoundNode? FindBoundCallAtOffset(
        BoundModule? boundModule,
        int offset,
        string? target = null)
    {
        if (boundModule == null)
            return null;

        return Descendants(boundModule)
            .Where(node => node switch
            {
                BoundCallExpression expression => expression.Span.Contains(offset)
                    && (target == null || expression.Target == target),
                BoundCallStatement statement => statement.Span.Contains(offset)
                    && (target == null || statement.Target == target),
                BoundNewExpression creation => creation.TypeNameSpan.Contains(offset)
                    && (target == null || creation.Type.DisplayString == target),
                BoundExpressionCallExpression expressionCall => expressionCall.Span.Contains(offset),
                _ => false,
            })
            .OrderBy(node => node.Span.Length)
            .FirstOrDefault();
    }

    private static SymbolId? FindBoundSymbolId(
        BoundModule boundModule,
        SymbolLookupResult result,
        int offset)
    {
        var variable = Descendants(boundModule)
            .OfType<BoundVariableExpression>()
            .Where(expression => expression.Span.Contains(offset))
            .Where(expression => string.Equals(
                expression.Variable.Name,
                result.Name,
                StringComparison.Ordinal))
            .OrderBy(expression => expression.Span.Length)
            .FirstOrDefault();
        if (variable != null)
            return variable.SymbolId.IsNone ? null : variable.SymbolId;

        var field = Descendants(boundModule)
            .OfType<BoundFieldAccessExpression>()
            .Where(expression => expression.FieldNameSpan.Contains(offset))
            .Where(expression => string.Equals(
                expression.FieldName,
                result.Name,
                StringComparison.Ordinal))
            .OrderBy(expression => expression.Span.Length)
            .FirstOrDefault();
        if (field?.ResolvedFields.FirstOrDefault(symbol =>
                string.Equals(symbol.Name, result.Name, StringComparison.Ordinal)
                && !symbol.Id.IsNone) is { } resolvedField)
        {
            return resolvedField.Id;
        }

        var boundCall = FindBoundCallAtOffset(boundModule, offset);
        switch (boundCall)
        {
            case BoundCallExpression expression:
                if (expression.ReceiverSymbol is { } expressionReceiver
                    && expression.ReceiverSpan?.Contains(offset) == true
                    && string.Equals(expressionReceiver.Name, result.Name, StringComparison.Ordinal))
                {
                    return expressionReceiver.Id.IsNone ? null : expressionReceiver.Id;
                }
                // A native member call (`worker.Pick(1)`) binds with the synthetic target
                // "<expression-call>"; its resolved callee carries the name instead.
                if (expression.CalleeSpan.Contains(offset)
                    && (CallTargetMatchesName(expression.Target, result.Name)
                        || expression.ResolvedSymbol is { } resolvedCallee
                            && CallTargetMatchesName(resolvedCallee.Name, result.Name))
                    && expression.ResolvedSymbolId is { IsNone: false } expressionId)
                {
                    return expressionId;
                }
                break;
            case BoundCallStatement statement:
                if (statement.ReceiverSymbol is { } statementReceiver
                    && statement.ReceiverSpan?.Contains(offset) == true
                    && string.Equals(statementReceiver.Name, result.Name, StringComparison.Ordinal))
                {
                    return statementReceiver.Id.IsNone ? null : statementReceiver.Id;
                }
                if (statement.CalleeSpan.Contains(offset)
                    && CallTargetMatchesName(statement.Target, result.Name)
                    && statement.ResolvedSymbolId is { IsNone: false } statementId)
                {
                    return statementId;
                }
                break;
            case BoundNewExpression creation
                when string.Equals(creation.Type.DisplayString, result.Name, StringComparison.Ordinal)
                     && creation.TypeNameSpan.Contains(offset)
                     && creation.ResolvedTypeSymbolId is { IsNone: false } typeId:
                return typeId;
        }

        var declarationAtOffset = boundModule.SymbolsById.Values
            .Where(symbol => symbol.DeclarationSpan.Contains(offset))
            .Where(symbol =>
                string.Equals(symbol.Name, result.Name, StringComparison.Ordinal)
                || symbol.Name.EndsWith("." + result.Name, StringComparison.Ordinal))
            .OrderBy(symbol => symbol.DeclarationSpan.Length)
            .Select(symbol => (SymbolId?)symbol.Id)
            .FirstOrDefault();
        if (declarationAtOffset != null)
            return declarationAtOffset;

        var definitionSpan = result.DefinitionSpan ?? result.Span;
        return boundModule.SymbolsById.Values
            .Where(symbol =>
                symbol.DeclarationSpan == definitionSpan
                || symbol.DefinitionSpan == definitionSpan)
            .Where(symbol =>
                string.Equals(symbol.Name, result.Name, StringComparison.Ordinal)
                || symbol.Name.EndsWith("." + result.Name, StringComparison.Ordinal))
            .Select(symbol => (SymbolId?)symbol.Id)
            .FirstOrDefault();
    }

    public static IReadOnlyList<TextSpan> FindBoundReferences(
        BoundModule boundModule,
        SymbolId symbolId,
        bool includeDeclaration,
        IReadOnlyList<IndexedTypeReference>? typeReferences = null)
    {
        ArgumentNullException.ThrowIfNull(boundModule);
        if (symbolId.IsNone)
            return Array.Empty<TextSpan>();

        var references = new List<TextSpan>();
        if (includeDeclaration
            && boundModule.SymbolsById.TryGetValue(symbolId, out var declaration)
            && declaration.DeclarationSpan.Length > 0)
        {
            references.Add(declaration.DeclarationSpan);
        }

        foreach (var node in Descendants(boundModule))
        {
            switch (node)
            {
                case BoundVariableExpression variable
                    when variable.ResolvedSymbols.Any(symbol => symbol.Id == symbolId):
                    references.Add(variable.Span);
                    break;
                case BoundFieldAccessExpression field
                    when field.ResolvedFields.Any(symbol => symbol.Id == symbolId):
                    references.Add(field.FieldNameSpan);
                    break;
                case BoundCallExpression call
                    when call.CalleeSpan.Length > 0
                        && call.ResolvedSymbols.Any(symbol => symbol.Id == symbolId):
                    references.Add(call.CalleeSpan);
                    break;
                case BoundCallExpression call when call.ReceiverSymbolId == symbolId:
                    references.Add(call.ReceiverSpan ?? call.Span);
                    break;
                case BoundCallStatement call
                    when call.ResolvedSymbols.Any(symbol => symbol.Id == symbolId):
                    references.Add(call.CalleeSpan);
                    break;
                case BoundCallStatement call when call.ReceiverSymbolId == symbolId:
                    references.Add(call.ReceiverSpan ?? call.Span);
                    break;
                case BoundNewExpression creation when creation.ResolvedTypeSymbolId == symbolId:
                    references.Add(creation.TypeNameSpan);
                    break;
                case BoundNewExpression creation
                    when creation.ResolvedConstructors.Any(symbol => symbol.Id == symbolId):
                    references.Add(creation.TypeNameSpan);
                    break;
            }
        }

        if (typeReferences != null)
        {
            references.AddRange(typeReferences
                .Where(reference => reference.SymbolId == symbolId)
                .Select(reference => reference.Span));
        }

        return references
            .Distinct()
            .OrderBy(span => span.Start)
            .ThenBy(span => span.End)
            .ToArray();
    }

    private static bool CallTargetMatchesName(string target, string name)
    {
        if (string.Equals(target, name, StringComparison.Ordinal))
            return true;

        var lastDot = target.LastIndexOf('.');
        return lastDot >= 0
            && string.Equals(target[(lastDot + 1)..], name, StringComparison.Ordinal);
    }

    private static IEnumerable<BoundNode> Descendants(BoundNode node)
    {
        yield return node;
        foreach (var child in node.ChildNodes)
        {
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    /// <summary>
    /// Get all symbols visible at a given position (for completions).
    /// </summary>
    public static IReadOnlyList<VisibleSymbol> GetVisibleSymbolsAtPosition(ModuleNode ast, int line, int column, string source)
    {
        var offset = GetOffset(source, line, column);
        var visitor = new SymbolFinderVisitor(offset, source);
        return visitor.GetVisibleSymbols(ast);
    }

    /// <summary>
    /// Find a symbol definition by name.
    /// </summary>
    public static AstNode? FindDefinition(ModuleNode ast, string name)
    {
        // Check functions
        var func = ast.Functions.FirstOrDefault(f => f.Name == name);
        if (func != null) return func;

        // Check classes
        var cls = ast.Classes.FirstOrDefault(c => c.Name == name);
        if (cls != null) return cls;

        // Check interfaces
        var iface = ast.Interfaces.FirstOrDefault(i => i.Name == name);
        if (iface != null) return iface;

        // Check enums
        var enumDef = ast.Enums.FirstOrDefault(e => e.Name == name);
        if (enumDef != null) return enumDef;

        // Check delegates
        var del = ast.Delegates.FirstOrDefault(d => d.Name == name);
        if (del != null) return del;

        return null;
    }

    /// <summary>
    /// Find a function by name.
    /// </summary>
    public static FunctionNode? FindFunction(ModuleNode ast, string name)
    {
        return ast.Functions.FirstOrDefault(f => f.Name == name);
    }

    /// <summary>
    /// Find a method in a class.
    /// </summary>
    public static MethodNode? FindMethod(ClassDefinitionNode cls, string name)
    {
        return cls.Methods.FirstOrDefault(m => m.Name == name);
    }

    /// <summary>
    /// Extracts an identifier at the given offset in the source.
    /// </summary>
    private static string? ExtractIdentifierAtOffset(string source, int offset)
    {
        if (offset < 0 || offset >= source.Length)
            return null;

        // Find the start of the identifier
        var start = offset;
        while (start > 0 && IsIdentifierChar(source[start - 1]))
        {
            start--;
        }

        // Find the end of the identifier
        var end = offset;
        while (end < source.Length && IsIdentifierChar(source[end]))
        {
            end++;
        }

        if (start == end)
            return null;

        return source.Substring(start, end - start);
    }

    private static bool IsIdentifierChar(char c)
    {
        return char.IsLetterOrDigit(c) || c == '_';
    }

    /// <summary>
    /// Finds the context (function, class, method) at a given line.
    /// </summary>
    private static SymbolContext FindContextAtLine(ModuleNode ast, int line)
    {
        var context = new SymbolContext { Module = ast };

        // Check if we're inside a function
        foreach (var func in ast.Functions)
        {
            if (IsLineInSpan(line, func.Span, ast))
            {
                context.Function = func;
                break;
            }
        }

        // Check if we're inside a class
        foreach (var cls in ast.Classes)
        {
            if (IsLineInSpan(line, cls.Span, ast))
            {
                context.Class = cls;

                // Check if inside a method
                foreach (var method in cls.Methods)
                {
                    if (IsLineInSpan(line, method.Span, ast))
                    {
                        context.Method = method;
                        break;
                    }
                }

                // Check if inside a constructor
                foreach (var ctor in cls.Constructors)
                {
                    if (IsLineInSpan(line, ctor.Span, ast))
                    {
                        context.Constructor = ctor;
                        break;
                    }
                }

                break;
            }
        }

        // Check if we're inside an interface
        foreach (var iface in ast.Interfaces)
        {
            if (IsLineInSpan(line, iface.Span, ast))
            {
                context.Interface = iface;
                break;
            }
        }

        // Check if we're inside an enum
        foreach (var enumDef in ast.Enums)
        {
            if (IsLineInSpan(line, enumDef.Span, ast))
            {
                context.Enum = enumDef;
                break;
            }
        }

        return context;
    }

    /// <summary>
    /// Checks if a line is within a node's span.
    /// Uses the span's line info since offset-based spans may be incomplete.
    /// </summary>
    private static bool IsLineInSpan(int line, TextSpan span, ModuleNode module)
    {
        // The span.Line is the start line. We need to estimate the end line.
        // For now, assume the node extends to the end of the module unless we find a better indicator.
        return line >= span.Line;
    }

    /// <summary>
    /// Finds an identifier in the given context.
    /// </summary>
    private static SymbolLookupResult? FindIdentifierInContext(string identifier, SymbolContext context, ModuleNode ast, int line, string source)
    {
        // Check if it's a type name
        if (IsTypeName(identifier))
        {
            return CreateTypeResult(identifier, line, source);
        }

        // If we're in a function, check parameters and locals
        if (context.Function != null)
        {
            var func = context.Function;

            // Check if it's the function name itself
            if (func.Name == identifier)
            {
                return new SymbolLookupResult(
                    func.Name, "function", func.Output?.TypeName ?? "void",
                    func.Span, func.Span, func);
            }

            // Check parameters
            foreach (var param in func.Parameters)
            {
                if (param.Name == identifier)
                {
                    return new SymbolLookupResult(
                        param.Name, "parameter", param.TypeName,
                        param.Span, param.Span, param);
                }
            }

            // Check local bindings
            foreach (var stmt in func.Body)
            {
                if (stmt is BindStatementNode bind && bind.Name == identifier && bind.Span.Line <= line)
                {
                    return new SymbolLookupResult(
                        bind.Name,
                        bind.IsMutable ? "mutable variable" : "variable",
                        bind.TypeName,
                        bind.Span, bind.Span, bind);
                }
            }

            // It might be a reference to a parameter or local - return as reference
            var paramRef = func.Parameters.FirstOrDefault(p => p.Name == identifier);
            if (paramRef != null)
            {
                return new SymbolLookupResult(
                    identifier, "variable reference", paramRef.TypeName,
                    CreateSpanAtLine(line, source), paramRef.Span, null);
            }
        }

        // If we're in a method, check parameters and locals
        if (context.Method != null)
        {
            var method = context.Method;

            if (method.Name == identifier)
            {
                return new SymbolLookupResult(
                    method.Name, "method", method.Output?.TypeName ?? "void",
                    method.Span, method.Span, method);
            }

            foreach (var param in method.Parameters)
            {
                if (param.Name == identifier)
                {
                    return new SymbolLookupResult(
                        param.Name, "parameter", param.TypeName,
                        param.Span, param.Span, param);
                }
            }

            foreach (var stmt in method.Body)
            {
                if (stmt is BindStatementNode bind && bind.Name == identifier && bind.Span.Line <= line)
                {
                    return new SymbolLookupResult(
                        bind.Name,
                        bind.IsMutable ? "mutable variable" : "variable",
                        bind.TypeName,
                        bind.Span, bind.Span, bind);
                }
            }
        }

        // If we're in a class, check fields, properties, methods
        if (context.Class != null)
        {
            var cls = context.Class;

            if (cls.Name == identifier)
            {
                return new SymbolLookupResult(cls.Name, "class", null, cls.Span, cls.Span, cls);
            }

            foreach (var field in cls.Fields)
            {
                if (field.Name == identifier)
                {
                    return new SymbolLookupResult(
                        field.Name, "field", field.TypeName,
                        field.Span, field.Span, field);
                }
            }

            foreach (var prop in cls.Properties)
            {
                if (prop.Name == identifier)
                {
                    return new SymbolLookupResult(
                        prop.Name, "property", prop.TypeName,
                        prop.Span, prop.Span, prop);
                }
            }

            foreach (var method in cls.Methods)
            {
                if (method.Name == identifier)
                {
                    return new SymbolLookupResult(
                        method.Name, "method", method.Output?.TypeName ?? "void",
                        method.Span, method.Span, method);
                }
            }
        }

        // Check if it's an interface
        if (context.Interface != null)
        {
            var iface = context.Interface;

            if (iface.Name == identifier)
            {
                return new SymbolLookupResult(iface.Name, "interface", null, iface.Span, iface.Span, iface);
            }

            foreach (var method in iface.Methods)
            {
                if (method.Name == identifier)
                {
                    return new SymbolLookupResult(
                        method.Name, "method signature", method.Output?.TypeName ?? "void",
                        method.Span, method.Span, method);
                }
            }
        }

        // Check if it's an enum
        if (context.Enum != null)
        {
            var enumDef = context.Enum;

            if (enumDef.Name == identifier)
            {
                return new SymbolLookupResult(
                    enumDef.Name, "enum", enumDef.UnderlyingType,
                    enumDef.Span, enumDef.Span, enumDef);
            }

            foreach (var member in enumDef.Members)
            {
                if (member.Name == identifier)
                {
                    return new SymbolLookupResult(
                        member.Name, "enum member", null,
                        member.Span, member.Span, member);
                }
            }
        }

        // Check module-level definitions
        if (context.Module.Name == identifier)
        {
            return new SymbolLookupResult(
                context.Module.Name, "module", null,
                context.Module.Span, context.Module.Span, context.Module);
        }

        // Check all functions at module level
        foreach (var func in ast.Functions)
        {
            if (func.Name == identifier)
            {
                return new SymbolLookupResult(
                    func.Name, "function", func.Output?.TypeName ?? "void",
                    func.Span, func.Span, func);
            }
        }

        // Check all classes at module level
        foreach (var cls in ast.Classes)
        {
            if (cls.Name == identifier)
            {
                return new SymbolLookupResult(cls.Name, "class", null, cls.Span, cls.Span, cls);
            }
        }

        // Check all interfaces
        foreach (var iface in ast.Interfaces)
        {
            if (iface.Name == identifier)
            {
                return new SymbolLookupResult(iface.Name, "interface", null, iface.Span, iface.Span, iface);
            }
        }

        // Check all enums
        foreach (var enumDef in ast.Enums)
        {
            if (enumDef.Name == identifier)
            {
                return new SymbolLookupResult(
                    enumDef.Name, "enum", enumDef.UnderlyingType,
                    enumDef.Span, enumDef.Span, enumDef);
            }
        }

        // Check all delegates
        foreach (var del in ast.Delegates)
        {
            if (del.Name == identifier)
            {
                return new SymbolLookupResult(
                    del.Name, "delegate", del.Output?.TypeName ?? "void",
                    del.Span, del.Span, del);
            }
        }

        // Unknown identifier - return as reference
        return new SymbolLookupResult(
            identifier, "reference", null,
            CreateSpanAtLine(line, source), null, null);
    }

    /// <summary>
    /// Finds a literal or keyword at the given position.
    /// </summary>
    private static SymbolLookupResult? FindLiteralOrKeywordAtPosition(string source, int offset, int line, ModuleNode ast)
    {
        if (offset < 0 || offset >= source.Length)
            return null;

        var c = source[offset];

        // Check for numeric literal
        if (char.IsDigit(c))
        {
            var (numStr, _) = ExtractNumber(source, offset);
            if (numStr.Contains('.'))
            {
                return new SymbolLookupResult(numStr, "float literal", "FLOAT", CreateSpanAtLine(line, source));
            }
            return new SymbolLookupResult(numStr, "integer literal", "INT", CreateSpanAtLine(line, source));
        }

        // Check for string literal
        if (c == '"')
        {
            var strContent = ExtractString(source, offset);
            return new SymbolLookupResult(strContent, "string literal", "STRING", CreateSpanAtLine(line, source));
        }

        return null;
    }

    private static (string Value, int EndOffset) ExtractNumber(string source, int offset)
    {
        var start = offset;
        while (start > 0 && (char.IsDigit(source[start - 1]) || source[start - 1] == '.'))
        {
            start--;
        }

        var end = offset;
        while (end < source.Length && (char.IsDigit(source[end]) || source[end] == '.'))
        {
            end++;
        }

        return (source.Substring(start, end - start), end);
    }

    private static string ExtractString(string source, int offset)
    {
        // Find the end of the string
        var end = offset + 1;
        while (end < source.Length && source[end] != '"')
        {
            if (source[end] == '\\' && end + 1 < source.Length)
            {
                end += 2; // Skip escaped character
            }
            else
            {
                end++;
            }
        }

        if (end < source.Length)
        {
            end++; // Include closing quote
        }

        return source.Substring(offset, end - offset);
    }

    private static bool IsTypeName(string identifier)
    {
        // Check for built-in types: the native C# keywords, plus the retired 0.30 aliases and
        // internal spellings so hovering one still names the native type to write instead.
        return identifier switch
        {
            "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong" => true,
            "float" or "double" or "decimal" or "object" => true,
            "i8" or "i16" or "i32" or "i64" or "INT" => true,
            "u8" or "u16" or "u32" or "u64" => true,
            "f32" or "f64" or "FLOAT" => true,
            "str" or "string" or "STRING" => true,
            "bool" or "BOOL" => true,
            "void" or "VOID" => true,
            "char" or "CHAR" => true,
            _ => false
        };
    }

    private static SymbolLookupResult CreateTypeResult(string typeName, int line, string source)
    {
        // Hover text shows the native 0.30 spelling (`int`, `string`, `double`), never the
        // internal `INT`/`STRING` key or a retired alias.
        var nativeType = AttributeHelper.ToSurfaceSpelling(typeName);

        return new SymbolLookupResult(
            typeName, "type", nativeType,
            CreateSpanAtLine(line, source));
    }

    private static TextSpan CreateSpanAtLine(int line, string source)
    {
        var offset = GetLineStartOffset(source, line);
        return new TextSpan(offset, 1, line, 1);
    }

    private static int GetLineStartOffset(string source, int line)
    {
        var currentLine = 1;
        var offset = 0;

        for (var i = 0; i < source.Length; i++)
        {
            if (currentLine == line)
            {
                return offset;
            }

            if (source[i] == '\n')
            {
                currentLine++;
                offset = i + 1;
            }
        }

        return offset;
    }

    internal static int GetOffset(string source, int line, int column)
    {
        var currentLine = 1;
        var offset = 0;

        for (var i = 0; i < source.Length; i++)
        {
            if (currentLine == line)
            {
                return offset + column - 1;
            }

            if (source[i] == '\n')
            {
                currentLine++;
                offset = i + 1;
            }
        }

        if (currentLine == line)
        {
            return offset + column - 1;
        }

        return source.Length;
    }
}

/// <summary>
/// Represents the context at a position in the source.
/// </summary>
internal sealed class SymbolContext
{
    public required ModuleNode Module { get; init; }
    public FunctionNode? Function { get; set; }
    public ClassDefinitionNode? Class { get; set; }
    public MethodNode? Method { get; set; }
    public ConstructorNode? Constructor { get; set; }
    public InterfaceDefinitionNode? Interface { get; set; }
    public EnumDefinitionNode? Enum { get; set; }
}

public readonly record struct IndexedTypeReference(
    SymbolId SymbolId,
    string Name,
    TextSpan Span);

public sealed record TypeReferenceIndexResult(
    IReadOnlyList<IndexedTypeReference> References,
    IReadOnlySet<SymbolId> IncompleteSymbolIds);

/// <summary>
/// Builds an identity-aware index from parser-recorded type annotation spans.
/// </summary>
public static class TypeReferenceIndex
{
    public static IReadOnlyList<IndexedTypeReference> Build(
        ModuleNode ast,
        BoundModule boundModule,
        string source,
        IReadOnlyList<TypeSymbol>? workspaceTypeSymbols = null) =>
        BuildDetailed(ast, boundModule, source, workspaceTypeSymbols).References;

    public static TypeReferenceIndexResult BuildDetailed(
        ModuleNode ast,
        BoundModule boundModule,
        string source,
        IReadOnlyList<TypeSymbol>? workspaceTypeSymbols = null)
    {
        ArgumentNullException.ThrowIfNull(ast);
        ArgumentNullException.ThrowIfNull(boundModule);
        ArgumentNullException.ThrowIfNull(source);

        var typeSymbols = (workspaceTypeSymbols
                ?? boundModule.SymbolsById.Values.OfType<TypeSymbol>().ToArray())
            .Where(symbol => !symbol.Id.IsNone)
            .DistinctBy(symbol => symbol.Id)
            .ToArray();
        if (typeSymbols.Length == 0)
        {
            return new TypeReferenceIndexResult(
                Array.Empty<IndexedTypeReference>(),
                new HashSet<SymbolId>());
        }

        var references = new List<IndexedTypeReference>();
        var incompleteSymbolIds = new HashSet<SymbolId>();
        foreach (var creation in Calor.Compiler.Analysis.Dataflow.BoundNodeHelpers
                     .DescendantsAndSelf(boundModule)
                     .OfType<BoundNewExpression>())
        {
            AddBoundTypeReference(
                creation.TypeReference,
                source,
                typeSymbols,
                references,
                incompleteSymbolIds);
        }

        foreach (var node in DescendantsAndSelf(ast))
        {
            switch (node)
            {
                case OutputNode output:
                    AddTypePosition(output.TypeName, output.TypeNameSpan);
                    break;
                case ParameterNode parameter:
                    AddTypePosition(parameter.TypeName, parameter.TypeNameSpan);
                    break;
                case ClassFieldNode field:
                    AddTypePosition(field.TypeName, field.TypeNameSpan);
                    break;
                case PropertyNode property:
                    AddTypePosition(property.TypeName, property.TypeNameSpan);
                    break;
                case BindStatementNode bind
                    when bind.TypeName != null
                         && bind.TypeNameSpan.Length == 0
                         && bind.Initializer is ArrayCreationNode
                             or MultiDimArrayCreationNode
                             or ListCreationNode
                             or DictionaryCreationNode
                             or SetCreationNode:
                    break;
                case BindStatementNode bind when bind.TypeName != null:
                    AddTypePosition(bind.TypeName, bind.TypeNameSpan);
                    break;
                case ClassDefinitionNode cls:
                    if (cls.BaseClassSpan is { } baseSpan)
                        AddTypePosition(cls.BaseClass, baseSpan);
                    else
                        MarkIncompleteAnnotation(cls.BaseClass);
                    foreach (var interfaceSpan in cls.ImplementedInterfaceSpans)
                        AddAnnotation(interfaceSpan, source, typeSymbols, references);
                    if (cls.ImplementedInterfaces.Count > 0
                        && cls.ImplementedInterfaceSpans.Count == 0)
                    {
                        foreach (var interfaceName in cls.ImplementedInterfaces)
                            MarkIncompleteAnnotation(interfaceName);
                    }
                    break;
                case InterfaceDefinitionNode @interface:
                    foreach (var interfaceBaseSpan in @interface.BaseInterfaceSpans)
                        AddAnnotation(interfaceBaseSpan, source, typeSymbols, references);
                    if (@interface.BaseInterfaces.Count > 0
                        && @interface.BaseInterfaceSpans.Count == 0)
                    {
                        foreach (var baseInterface in @interface.BaseInterfaces)
                            MarkIncompleteAnnotation(baseInterface);
                    }
                    break;
                case CatchClauseNode @catch:
                    AddTypePosition(@catch.ExceptionType, @catch.ExceptionTypeSpan);
                    break;
                case ArrayCreationNode array:
                    AddTypePosition(array.ElementType, array.ElementTypeSpan);
                    break;
                case MultiDimArrayCreationNode array:
                    AddTypePosition(array.ElementType, array.ElementTypeSpan);
                    break;
                case ForeachStatementNode @foreach:
                    AddTypePosition(@foreach.VariableType, @foreach.VariableTypeSpan);
                    break;
                case ListCreationNode list:
                    AddTypePosition(list.ElementType, list.ElementTypeSpan);
                    break;
                case DictionaryCreationNode dictionary:
                    AddTypePosition(dictionary.KeyType, dictionary.KeyTypeSpan);
                    AddTypePosition(dictionary.ValueType, dictionary.ValueTypeSpan);
                    break;
                case SetCreationNode set:
                    AddTypePosition(set.ElementType, set.ElementTypeSpan);
                    break;
                case TypeOperationNode operation:
                    AddTypePosition(operation.TargetType, operation.TargetTypeSpan);
                    break;
                case IsPatternNode pattern:
                    AddTypePosition(pattern.TargetType, pattern.TargetTypeSpan);
                    break;
                case TypeOfExpressionNode typeOf:
                    AddTypePosition(typeOf.TypeName, typeOf.TypeNameSpan);
                    break;
                case SizeOfNode sizeOf:
                    AddTypePosition(sizeOf.TypeName, sizeOf.TypeNameSpan);
                    break;
                case StackAllocNode stackAlloc:
                    AddTypePosition(stackAlloc.ElementType, stackAlloc.ElementTypeSpan);
                    break;
                case FixedStatementNode fixedStatement:
                    AddTypePosition(fixedStatement.PointerType, fixedStatement.PointerTypeSpan);
                    break;
                case EventDefinitionNode @event:
                    AddTypePosition(@event.DelegateType, @event.DelegateTypeSpan);
                    break;
                case LambdaParameterNode lambdaParameter:
                    AddTypePosition(lambdaParameter.TypeName, lambdaParameter.TypeNameSpan);
                    break;
                case QuantifierVariableNode quantifier:
                    AddTypePosition(quantifier.TypeName, quantifier.TypeNameSpan);
                    break;
                case PositionalPatternNode positionalPattern:
                    AddTypePosition(
                        positionalPattern.TypeName,
                        positionalPattern.TypeNameSpan);
                    break;
                case PropertyPatternNode propertyPattern:
                    AddTypePosition(
                        propertyPattern.TypeName,
                        propertyPattern.TypeNameSpan);
                    break;
                case TypePatternNode typePattern:
                    AddTypePosition(typePattern.TypeName, typePattern.TypeNameSpan);
                    break;
                case RecordCreationNode recordCreation:
                    AddTypePosition(
                        recordCreation.TypeName,
                        recordCreation.TypeNameSpan);
                    break;
                case FieldDefinitionNode fieldDefinition:
                    AddTypePosition(
                        fieldDefinition.TypeName,
                        fieldDefinition.TypeNameSpan);
                    break;
                case TypeConstraintNode constraint:
                    MarkIncompleteAnnotation(constraint.TypeName);
                    break;
                case GenericTypeNode genericType:
                    AddTypePosition(genericType.TypeName, genericType.TypeNameSpan);
                    foreach (var typeArgument in genericType.TypeArguments)
                        MarkIncompleteAnnotation(typeArgument);
                    break;
                case RefinementTypeNode refinement:
                    AddTypePosition(
                        refinement.BaseTypeName,
                        refinement.BaseTypeNameSpan);
                    break;
                case IndexedTypeNode indexed:
                    AddTypePosition(indexed.BaseTypeName, indexed.BaseTypeNameSpan);
                    break;
            }
        }

        return new TypeReferenceIndexResult(
            references
                .Distinct()
                .OrderBy(reference => reference.Span.Start)
                .ThenBy(reference => reference.Span.End)
                .ToArray(),
            incompleteSymbolIds);

        void AddTypePosition(string? typeName, TextSpan? span)
        {
            if (string.IsNullOrWhiteSpace(typeName))
                return;

            if (span is { Length: > 0 })
                AddAnnotation(span.Value, source, typeSymbols, references);
            else
                MarkIncompleteAnnotation(typeName);
        }

        void MarkIncompleteAnnotation(string? annotation)
        {
            if (string.IsNullOrWhiteSpace(annotation))
                return;

            var annotationSpan = annotation.AsSpan();
            var identifiers = ScanIdentifiers(annotationSpan);
            for (var index = 0; index < identifiers.Count; index++)
            {
                var symbol = ResolveTypeSymbol(
                    annotationSpan,
                    identifiers,
                    index,
                    typeSymbols);
                if (symbol is { Id.IsNone: false })
                    incompleteSymbolIds.Add(symbol.Id);
            }
        }
    }

    private static void AddAnnotation(
        TextSpan annotationSpan,
        string source,
        IReadOnlyList<TypeSymbol> typeSymbols,
        ICollection<IndexedTypeReference> references)
    {
        if (annotationSpan.Length <= 0
            || annotationSpan.Start < 0
            || annotationSpan.End > source.Length)
        {
            return;
        }

        var annotation = source.AsSpan(annotationSpan.Start, annotationSpan.Length);
        var identifiers = ScanIdentifiers(annotation);
        for (var index = 0; index < identifiers.Count; index++)
        {
            var identifier = identifiers[index];
            var symbol = ResolveTypeSymbol(annotation, identifiers, index, typeSymbols);
            if (symbol == null)
                continue;

            references.Add(new IndexedTypeReference(
                symbol.Id,
                identifier.Text,
                CreateSubspan(annotationSpan, source, identifier.Start, identifier.Length)));
        }
    }

    private static void AddBoundTypeReference(
        BoundTypeReference reference,
        string source,
        IReadOnlyList<TypeSymbol> typeSymbols,
        ICollection<IndexedTypeReference> references,
        ISet<SymbolId> incompleteSymbolIds)
    {
        var resolvedType = reference.ResolvedType
            ?? ResolveTypeSymbol(
                reference.Name,
                typeSymbols,
                reference.TypeArguments.Count);
        if (resolvedType is { Id.IsNone: false }
            && reference.Span.Length > 0
            && reference.Span.Start >= 0
            && reference.Span.End <= source.Length)
        {
            references.Add(new IndexedTypeReference(
                resolvedType.Id,
                source.Substring(reference.Span.Start, reference.Span.Length),
                reference.Span));
        }
        else if (resolvedType is { Id.IsNone: false })
        {
            incompleteSymbolIds.Add(resolvedType.Id);
        }

        foreach (var typeArgument in reference.TypeArguments)
        {
            AddBoundTypeReference(
                typeArgument,
                source,
                typeSymbols,
                references,
                incompleteSymbolIds);
        }
    }

    private static TypeSymbol? ResolveTypeSymbol(
        string typeName,
        IReadOnlyList<TypeSymbol> typeSymbols,
        int? explicitArity = null)
    {
        if (!TryGetLookupName(typeName, explicitArity, out var lookupName))
            return null;

        var simpleLookupName = lookupName[
            (lookupName.LastIndexOf('.') + 1)..];
        var matches = lookupName.Contains('.', StringComparison.Ordinal)
            ? typeSymbols.Where(symbol =>
                string.Equals(
                    symbol.QualifiedName,
                    lookupName,
                    StringComparison.Ordinal)
                || symbol.QualifiedName.EndsWith(
                    "." + lookupName,
                    StringComparison.Ordinal))
            : typeSymbols.Where(symbol =>
                string.Equals(
                    symbol.QualifiedName[
                        (symbol.QualifiedName.LastIndexOf('.') + 1)..],
                    simpleLookupName,
                    StringComparison.Ordinal));
        return SingleTypeIdentity(matches);
    }

    /// <summary>
    /// Returns the one type identity among <paramref name="candidates"/>, or null when
    /// none or several match. The parts of a type declared across files share a
    /// qualified name and count as one candidate; the first part represents them.
    /// </summary>
    public static TypeSymbol? SingleTypeIdentity(IEnumerable<TypeSymbol> candidates)
    {
        TypeSymbol? first = null;
        foreach (var candidate in candidates)
        {
            if (first == null)
                first = candidate;
            else if (!string.Equals(first.QualifiedName, candidate.QualifiedName, StringComparison.Ordinal))
                return null;
        }
        return first;
    }

    private static bool TryGetLookupName(
        string? typeName,
        int? explicitArity,
        out string lookupName)
    {
        lookupName = string.Empty;
        if (string.IsNullOrWhiteSpace(typeName))
            return false;

        lookupName = TypeIdentity.ToLookupName(typeName, explicitArity);
        return true;
    }

    private static TypeSymbol? ResolveTypeSymbol(
        ReadOnlySpan<char> annotation,
        IReadOnlyList<IdentifierPart> identifiers,
        int index,
        IReadOnlyList<TypeSymbol> typeSymbols)
    {
        var identifier = identifiers[index];
        var chainStart = index;
        while (chainStart > 0
               && IsQualifiedSeparator(
                   annotation,
                   identifiers[chainStart - 1].End,
                   identifiers[chainStart].Start))
        {
            chainStart--;
        }

        var chainEnd = index;
        while (chainEnd + 1 < identifiers.Count
               && IsQualifiedSeparator(
                   annotation,
                   identifiers[chainEnd].End,
                   identifiers[chainEnd + 1].Start))
        {
            chainEnd++;
        }

        if (chainStart != chainEnd)
        {
            if (index != chainEnd)
                return null;

            var qualifiedName = string.Join(
                ".",
                identifiers.Skip(chainStart).Take(chainEnd - chainStart + 1)
                    .Select(part => part.Text));
            var qualifiedMatches = typeSymbols
                .Where(symbol =>
                    string.Equals(symbol.Name, identifier.Text, StringComparison.Ordinal)
                    && (string.Equals(
                            symbol.QualifiedName,
                            qualifiedName,
                            StringComparison.Ordinal)
                        || symbol.QualifiedName.EndsWith(
                            "." + qualifiedName,
                            StringComparison.Ordinal)));
            return SingleTypeIdentity(qualifiedMatches);
        }

        return SingleTypeIdentity(typeSymbols
            .Where(symbol => string.Equals(symbol.Name, identifier.Text, StringComparison.Ordinal)));
    }

    private static bool IsQualifiedSeparator(
        ReadOnlySpan<char> annotation,
        int previousEnd,
        int nextStart)
    {
        var sawDot = false;
        for (var i = previousEnd; i < nextStart; i++)
        {
            if (annotation[i] == '.')
            {
                if (sawDot)
                    return false;
                sawDot = true;
            }
            else if (!char.IsWhiteSpace(annotation[i]))
            {
                return false;
            }
        }

        return sawDot;
    }

    private static List<IdentifierPart> ScanIdentifiers(ReadOnlySpan<char> annotation)
    {
        var result = new List<IdentifierPart>();
        for (var index = 0; index < annotation.Length;)
        {
            if (!IsIdentifierStart(annotation[index]))
            {
                index++;
                continue;
            }

            var start = index++;
            while (index < annotation.Length && IsIdentifierPart(annotation[index]))
                index++;

            result.Add(new IdentifierPart(
                annotation[start..index].ToString(),
                start,
                index - start));
        }

        return result;
    }

    private static TextSpan CreateSubspan(
        TextSpan annotationSpan,
        string source,
        int relativeStart,
        int length)
    {
        var line = annotationSpan.Line;
        var column = annotationSpan.Column;
        for (var offset = annotationSpan.Start;
             offset < annotationSpan.Start + relativeStart;
             offset++)
        {
            if (source[offset] == '\n')
            {
                line++;
                column = 1;
            }
            else
            {
                column++;
            }
        }

        return new TextSpan(annotationSpan.Start + relativeStart, length, line, column);
    }

    private static IEnumerable<AstNode> DescendantsAndSelf(AstNode node)
    {
        yield return node;
        foreach (var child in Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node))
        {
            foreach (var descendant in DescendantsAndSelf(child))
                yield return descendant;
        }
    }

    private static bool IsIdentifierStart(char value) =>
        char.IsLetter(value) || value == '_';

    private static bool IsIdentifierPart(char value) =>
        char.IsLetterOrDigit(value) || value == '_';

    private readonly record struct IdentifierPart(
        string Text,
        int Start,
        int Length)
    {
        public int End => Start + Length;
    }
}
