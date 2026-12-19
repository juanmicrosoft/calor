using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;

namespace Calor.KernelMutations;

internal static class Program
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Input(string Path, string LogicalPath, string Sha256, string Stratum, string Layer);
    private sealed record Seed(string Function, string Original, string Replacement, string Sha256);
    private sealed record Provenance(string Path, string Sha256, string Predicate, string DeclarationId);
    private sealed record Edit(string LogicalPath, string SourceSha256, string Function, int CallableStart,
        int Start, int End, string Family, string Variant, string? Replacement, string? Reason,
        Provenance? Provenance = null);
    private sealed record Row(int Id, Edit Edit, string? MutantSha256, int? DuplicateOf);

    private static readonly Seed[] Seeds =
    [
        new("QuoteWithSurcharge", "(> total (+ cap 10))", "(total > (cap + 10))",
            "b82b50c3a7402536a9c24c9fce2a175f1ab6e4a461687f904a7fa6e6a505bab6"),
        new("AwardWithFloor", "(< (+ total 10) minPoints)", "((total + 10) < minPoints)",
            "50a978bd740d2411fc7b12622f9db78fb484969b8f992579da73087c6bef833b"),
        new("GrantRequests", "(> requested (+ maxAllowed 5))", "(requested > (maxAllowed + 5))",
            "58ad887be19054afc24658b2a43fd72ac6f42a41627868e6fea0158d677a7de1")
    ];

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static int Main(string[] args)
    {
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            const string root = "bench/proof-yield";
            Input[] inputs;
            if (args is ["--source", var file])
                inputs = [new(file, Path.GetFileName(file), Hash(File.ReadAllBytes(file)), "fixture", "hand")];
            else if (args.Length == 0)
            {
                using var manifest = JsonDocument.Parse(File.ReadAllBytes($"{root}/manifest.json"));
                inputs = manifest.RootElement.GetProperty("files").Deserialize<Input[]>(Json)!
                    .Where(i => i.Stratum == "kernel" && i.Layer == "hand")
                    .OrderBy(i => i.LogicalPath, StringComparer.Ordinal).ToArray();
                if (inputs.Length != 11 || inputs.Select(i => i.LogicalPath).Distinct().Count() != 11)
                    throw new InvalidDataException("Expected 11 distinct frozen hand kernels.");
            }
            else throw new InvalidDataException("Usage: Calor.KernelMutations [--source FILE]");

            var generated = new List<Row>();
            var seeded = new List<Row>();
            var files = new List<object>();
            foreach (var input in inputs)
            {
                var bytes = File.ReadAllBytes(input.Stratum == "fixture" ? input.Path : $"{root}/{input.Path}");
                if (Hash(bytes) != input.Sha256)
                    throw new InvalidDataException($"Source hash mismatch: {input.LogicalPath}");
                var generator = new Generator(input, bytes);
                files.Add(new { input.LogicalPath, input.Sha256, generator.FunctionCount });
                var first = new Dictionary<string, int>();
                foreach (var edit in generator.Edits.OrderBy(e => e.CallableStart).ThenBy(e => e.Start)
                    .ThenBy(e => e.End).ThenBy(e => e.Family, StringComparer.Ordinal)
                    .ThenBy(e => e.Replacement, StringComparer.Ordinal).ThenBy(e => e.Variant, StringComparer.Ordinal))
                {
                    var rows = edit.Provenance == null ? generated : seeded;
                    var id = rows.Count + 1;
                    string? hash = null;
                    int? duplicate = null;
                    if (edit.Replacement != null)
                    {
                        hash = Hash([.. bytes[..edit.Start], .. Utf8.GetBytes(edit.Replacement), .. bytes[edit.End..]]);
                        if (rows == generated && !first.TryAdd(hash, id)) duplicate = first[hash];
                    }
                    rows.Add(new(id, edit, hash, duplicate));
                }
            }
            if (args.Length == 0 && seeded.Count != Seeds.Length)
                throw new InvalidDataException("Expected three W5B starter predicates.");
            var unproduced = generated.Count(r => r.Edit.Reason != null);
            JsonSerializer.Serialize(Console.OpenStandardOutput(), new
            {
                schemaVersion = 1, files, produced = generated.Count - unproduced, unproduced, generated, seeded
            }, Json);
            return unproduced == 0 ? 0 : 2;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or DecoderFallbackException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private sealed class Generator
    {
        private readonly string source;
        private readonly Token[] tokens;
        private readonly ILookup<TextSpan, BoundBinaryExpression> additions;
        public List<Edit> Edits { get; } = [];
        public int FunctionCount { get; }

        public Generator(Input input, byte[] bytes)
        {
            var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            source = Utf8.GetString(bytes, bom, bytes.Length - bom);
            int Offset(int position) => bom + Utf8.GetByteCount(source.AsSpan(0, position));
            var diagnostics = new DiagnosticBag();
            var stream = new Lexer(source, diagnostics).TokenizeAllForParser();
            var module = new Parser(stream, diagnostics).Parse();
            if (diagnostics.HasErrors)
                throw new InvalidDataException($"{input.LogicalPath}: {string.Join("; ", diagnostics)}");
            tokens = stream.Where(t => t.Kind is not (TokenKind.Dedent or TokenKind.Eof)).ToArray();
            var bound = new Binder(new DiagnosticBag()).Bind(module);
            additions = WalkBound(bound).OfType<BoundBinaryExpression>()
                .Where(b => b.Operator == BinaryOperator.Add).ToLookup(b => b.Span);
            var declarations = RecursiveAstWalker.DescendantsAndSelf(module).Distinct().ToArray();
            var functions = declarations.OfType<FunctionNode>().Select(f => (f.Name, f.Span, f.Body))
                .Concat(declarations.OfType<MethodNode>().Select(m => (m.Name, m.Span, m.Body))).ToArray();
            FunctionCount = functions.Length;
            if (FunctionCount == 0) throw new InvalidDataException($"No functions: {input.LogicalPath}");
            foreach (var function in functions)
            {
                void Add(int start, int end, string family, string variant, string? replacement,
                    string? reason = null, Provenance? provenance = null) =>
                    Edits.Add(new(input.LogicalPath, input.Sha256, function.Name, Offset(function.Span.Start),
                        Offset(start), Offset(end), family, variant, replacement, reason, provenance));

                var nodes = function.Body.SelectMany(WalkBody).Distinct().ToArray();
                foreach (var node in nodes)
                {
                    switch (node)
                    {
                        case IntLiteralNode literal when !literal.IsUnsigned:
                            Integer(literal, literal.Span, literal.Value, Add);
                            break;
                        case UnaryOperationNode { Operator: UnaryOperator.Negate, Operand: IntLiteralNode number }
                            when !number.IsUnsigned:
                            Integer(number, node.Span, -(BigInteger)number.Value, Add);
                            break;
                        case BinaryOperationNode binary:
                            Binary(binary, Add);
                            break;
                        case IfStatementNode branch:
                            Branch(branch, Add);
                            break;
                    }
                }

                if (input.Stratum == "kernel" && input.LogicalPath.StartsWith("kernels/W5B-", StringComparison.Ordinal)
                    && Seeds.SingleOrDefault(s => s.Function == function.Name) is { } seed)
                {
                    var path = $"bench/phase0-agent-native/pairs/{input.LogicalPath.Split('/')[1]}/calor/{Path.GetFileName(input.LogicalPath)}";
                    var original = File.ReadAllBytes(path);
                    if (Hash(original) != seed.Sha256 || !Utf8.GetString(original).Contains("§IF{if1} " + seed.Original, StringComparison.Ordinal))
                        throw new InvalidDataException($"Starter predicate mismatch: {path}");
                    var decision = nodes.OfType<IfStatementNode>().Single();
                    var start = decision.Condition.Span.Start;
                    var end = decision.Condition.Span.End;
                    Add(start, end, "W5B", seed.Function, seed.Replacement, provenance:
                        new(path, seed.Sha256, seed.Original, "f003"));
                }
            }
        }

        private delegate void Emit(int start, int end, string family, string variant, string? replacement,
            string? reason = null, Provenance? provenance = null);

        private static IEnumerable<BoundNode> WalkBound(BoundNode node)
        {
            yield return node;
            foreach (var child in node.ChildNodes.SelectMany(WalkBound)) yield return child;
        }

        private static IEnumerable<AstNode> WalkBody(AstNode node)
        {
            if (node is RequiresNode or EnsuresNode or InvariantNode or RefinementTypeNode or EffectsNode or FunctionNode)
                yield break;
            yield return node;
            if (node is UnaryOperationNode { Operator: UnaryOperator.Negate, Operand: IntLiteralNode }) yield break;
            foreach (var child in RecursiveAstWalker.GetAllChildren(node).SelectMany(WalkBody)) yield return child;
        }

        private void Integer(IntLiteralNode literal, TextSpan span, BigInteger value, Emit add)
        {
            var authored = tokens.Where(t => t.Kind == TokenKind.IntLiteral && literal.Span.Contains(t.Span.Start)).ToArray();
            if (authored.Length == 0 && span.Length == 0) return;
            var suffix = authored is [var token] && token.Text[^1] is 'L' or 'l' ? token.Text[^1..] : "";
            foreach (var delta in new[] { -1, 1 })
            {
                var variant = delta == 1 ? "+1" : "-1";
                if (authored.Length != 1)
                    add(span.Start, span.End, "integer", variant, null, "Ambiguous integer span");
                else
                    add(span.Start, span.End, "integer", variant, (value + delta).ToString() + suffix);
            }
        }

        private void Binary(BinaryOperationNode binary, Emit add)
        {
            var symbol = binary.Operator switch
            {
                BinaryOperator.Add => "+", BinaryOperator.Subtract => "-", BinaryOperator.Multiply => "*",
                BinaryOperator.Divide => "/", BinaryOperator.Modulo => "%", BinaryOperator.LessThan => "<",
                BinaryOperator.LessOrEqual => "<=", BinaryOperator.GreaterThan => ">", BinaryOperator.GreaterOrEqual => ">=",
                BinaryOperator.LeftShift => "<<", BinaryOperator.RightShift => ">>", _ => null
            };
            if (symbol == null) return;
            var left = binary.Left.Span;
            var right = binary.Right.Span;
            var candidates = tokens.Where(t => t.Span.Start >= left.End && t.Span.End <= right.Start).ToArray();
            var resolved = candidates is [var token] && token.Text == symbol;
            var site = resolved ? candidates[0].Span : binary.Span;
            void Replace(string family, string text) =>
                add(site.Start, site.End, family, text, resolved ? text : null, resolved ? null : "Ambiguous operator span");

            if (symbol is "<" or "<=" or ">" or ">=")
                Replace("boundary", symbol.Length == 1 ? symbol + "=" : symbol[..1]);
            else if (symbol.Length == 1)
                foreach (var replacement in "+-*/%")
                    if (replacement != symbol[0]) Replace("arithmetic", replacement.ToString());

            if (symbol == "*") return;
            if (symbol == "+")
            {
                var types = additions[binary.Span].Select(b => b.Type.DisplayString).Distinct().ToArray();
                if (types is ["INT" or "LONG" or "FLOAT" or "DECIMAL" or "UINT" or "ULONG" or "FLOAT[bits=32]"]
                    || types is [var type] && type.StartsWith("INT[bits=", StringComparison.Ordinal)) return;
                if (types is not ["STRING"])
                {
                    add(binary.Span.Start, binary.Span.End, "swap", symbol, null,
                        $"Unresolved addition type: {string.Join(",", types)}");
                    return;
                }
            }
            if (!resolved)
            {
                add(binary.Span.Start, binary.Span.End, "swap", symbol, null, "Ambiguous operand span");
                return;
            }
            // The parser includes explicit grouping in each child span. Only an
            // ungrouped binary child needs new parentheses when changing sides.
            string Operand(ExpressionNode operand)
            {
                var text = source[operand.Span.Start..operand.Span.End];
                return operand is BinaryOperationNode child && child.Left.Span.Start == child.Span.Start
                    ? $"({text})" : text;
            }
            add(left.Start, right.End, "swap", symbol, Operand(binary.Right)
                + source[left.End..right.Start] + Operand(binary.Left));
        }

        private void Branch(IfStatementNode branch, Emit add)
        {
            int LineStart(int position) => source.LastIndexOf('\n', position) + 1;
            int LineEnd(int position)
            {
                var newline = source.IndexOf('\n', position);
                return newline < 0 ? source.Length : newline + 1;
            }
            var start = LineStart(branch.Span.Start);
            var indent = branch.Span.Start - start;
            var arms = new List<IReadOnlyList<StatementNode>> { branch.ThenBody };
            arms.AddRange(branch.ElseIfClauses.Select(c => c.Body));
            if (branch.ElseBody != null) arms.Add(branch.ElseBody);
            var lines = tokens.Where(t => t.Span.Start >= branch.Span.Start)
                .DistinctBy(t => t.Span.Line).Skip(1).TakeWhile(t =>
                    t.Span.Column > indent + 1 || (t.Span.Column == indent + 1 && t.Kind == TokenKind.Else)).ToArray();
            if (lines.Length == 0 || arms.Any(a => a.Count == 0))
            {
                add(branch.Span.Start, branch.Span.End, "branch", "remove", null, "Missing arm extent");
                for (var i = 0; i < arms.Count; i++)
                    add(branch.Span.Start, branch.Span.End, "branch", $"arm-{i + 1}", null, "Missing arm extent");
                return;
            }
            var end = LineEnd(lines[^1].Span.Start);
            add(start, end, "branch", "remove", "");
            for (var i = 0; i < arms.Count; i++)
            {
                var first = arms[i][0].Span.Start;
                var bodyStart = LineStart(first);
                var width = first - bodyStart - indent;
                var bodyEnd = LineEnd(lines.TakeWhile(t => t.Span.Start < first || t.Span.Column > indent + 1).Last().Span.Start);
                var text = new StringBuilder();
                for (var pos = bodyStart; pos < bodyEnd; pos = LineEnd(pos))
                {
                    var line = source[pos..LineEnd(pos)];
                    if (width <= 0 || (!string.IsNullOrWhiteSpace(line) && !line.StartsWith(new string(' ', width), StringComparison.Ordinal)))
                    {
                        text.Clear();
                        break;
                    }
                    text.Append(string.IsNullOrWhiteSpace(line) ? line : line[width..]);
                }
                add(start, end, "branch", $"arm-{i + 1}", text.Length == 0 ? null : text.ToString(),
                    text.Length == 0 ? "Ambiguous arm indentation" : null);
            }
        }
    }
}
