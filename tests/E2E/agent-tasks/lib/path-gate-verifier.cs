using System.Reflection;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification.Z3;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

try
{
    var candidate = new GateProgram(args[1]);
    var reference = new GateProgram(args[2]);
    candidate.CheckSurface(reference, args[0]);
    candidate.Exercise(args[0]);
    Console.WriteLine($"Gate {args[0]} passed.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"Gate rejected: {error.GetBaseException().Message}");
    return 1;
}

sealed class GateProgram
{
    readonly CSharpCompilation compilation;
    readonly Dictionary<string, MethodDeclarationSyntax> methods;
    readonly Dictionary<string, FunctionNode> functions = new();
    readonly SyntaxTree[] trees;

    public GateProgram(string directory)
    {
        var files = Directory.GetFiles(directory, "*.calr").Order(StringComparer.Ordinal).ToArray();
        foreach (var file in files)
        {
            var diagnostics = new DiagnosticBag();
            var module = new Parser(new Lexer(File.ReadAllText(file), diagnostics).TokenizeAllForParser(), diagnostics).Parse();
            Require(!diagnostics.HasErrors, $"Cannot parse {Path.GetFileName(file)}: {string.Join("; ", diagnostics)}");
            void Native(AstNode node)
            {
                Require(node is not (CSharpInteropBlockNode or RawCSharpNode or RawCSharpExpressionNode),
                    "The gate requires native declarations and bodies.");
                foreach (var child in RecursiveAstWalker.GetAllChildren(node)) Native(child);
            }
            Native(module);
            foreach (var fn in module.Functions) functions.Add(fn.Name, fn);
        }
        trees = files.Select(file => CSharpSyntaxTree.ParseText(
            File.ReadAllText(Path.ChangeExtension(file, ".g.cs")), path: Path.GetFileName(file))).ToArray();
        compilation = CSharpCompilation.Create("GateProgram", GeneratedCSharpCompiler.AddImplicitUsings(trees, true),
            GeneratedCSharpCompiler.References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        methods = trees.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .ToDictionary(method => method.Identifier.ValueText);
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void Equal(object? expected, object? actual, string what) =>
        Require(Equals(expected, actual), $"{what}: expected '{expected}', got '{actual}'.");

    string Signature(MethodDeclarationSyntax method)
    {
        var symbol = compilation.GetSemanticModel(method.SyntaxTree).GetDeclaredSymbol(method)!;
        return $"{method.SyntaxTree.FilePath}:{symbol.ContainingType}:{symbol.DeclaredAccessibility}:{symbol.IsStatic}:" +
            $"{symbol.ReturnType}:{symbol.Name}({string.Join(",", symbol.Parameters.Select(p => $"{p.RefKind}:{p.Type}:{p.Name}"))})";
    }

    public void CheckSurface(GateProgram reference, string gate)
    {
        Require(methods.Keys.ToHashSet().SetEquals(reference.methods.Keys)
            && functions.Keys.ToHashSet().SetEquals(reference.functions.Keys), "Unexpected or missing gate function.");
        var classes = trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()).ToArray();
        foreach (var tree in trees)
        {
            Require(!tree.GetRoot().DescendantNodes().Any(n => n is AttributeSyntax or GlobalStatementSyntax
                || n is MemberDeclarationSyntax and not (NamespaceDeclarationSyntax or ClassDeclarationSyntax
                    or MethodDeclarationSyntax)), "Only the gate's classes and methods may execute.");
        }
        var trustedClasses = reference.trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .ToDictionary(c => c.Identifier.ValueText);
        Require(classes.Length == trustedClasses.Count, "Wrong class inventory.");
        foreach (var c in classes)
        {
            Require(trustedClasses.TryGetValue(c.Identifier.ValueText, out var original)
                && SyntaxFactory.AreEquivalent(c.WithMembers(default), original.WithMembers(default))
                && c.Parent is NamespaceDeclarationSyntax, $"Unexpected class declaration: {c.Identifier}.");
        }
        foreach (var (name, method) in methods)
        {
            var original = reference.methods[name];
            Equal(reference.Signature(original), Signature(method), name);
            Require(method.Body != null && method.TypeParameterList == null && !method.Modifiers.Any(SyntaxKind.ExternKeyword)
                && !method.Modifiers.Any(SyntaxKind.UnsafeKeyword), $"Unsupported method: {name}.");
            var fn = functions[name];
            var expected = reference.functions[name];
            Require(fn.Effects != null && expected.Effects != null
                && fn.Effects.EffectVariables.Count == 0
                && fn.Effects.Effects.OrderBy(p => p.Key).SequenceEqual(expected.Effects.Effects.OrderBy(p => p.Key)),
                $"Wrong declared effect row on {name}.");
            if (gate != "01" || name != "ValidateInput")
                CompareContracts(fn, expected);
            if (gate == "02")
                Require(SyntaxFactory.AreEquivalent(method.Body, original.Body), $"Task 02 changes rows only: {name} body changed.");
            var model = compilation.GetSemanticModel(method.SyntaxTree);
            var operation = model.GetOperation(method.Body!) ?? throw new InvalidOperationException($"Missing bound body: {name}");
            foreach (var op in operation.DescendantsAndSelf())
            {
                bool allowed = op switch
                {
                    IInvocationOperation call => call.TargetMethod.IsStatic && methods.ContainsKey(call.TargetMethod.Name)
                        && SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingAssembly, compilation.Assembly),
                    IObjectCreationOperation creation => creation.Type?.ToDisplayString() is
                        "System.ArgumentOutOfRangeException" or "System.ArgumentException" or "Calor.Runtime.ContractViolationException",
                    IFieldReferenceOperation field => field.Field.ContainingType.ToDisplayString() == "Calor.Runtime.ContractKind"
                        && field.Field.HasConstantValue,
                    IConversionOperation conversion => conversion.OperatorMethod == null && !conversion.Conversion.IsUserDefined,
                    IBinaryOperation binary => binary.OperatorMethod == null,
                    IUnaryOperation unary => unary.OperatorMethod == null,
                    ICompoundAssignmentOperation compound => compound.OperatorMethod == null,
                    IIncrementOrDecrementOperation increment => increment.OperatorMethod == null,
                    _ => op.Kind is OperationKind.Block or OperationKind.Conditional or OperationKind.Return
                        or OperationKind.VariableDeclarationGroup or OperationKind.VariableDeclaration
                        or OperationKind.VariableDeclarator or OperationKind.VariableInitializer or OperationKind.SimpleAssignment
                        or OperationKind.ExpressionStatement or OperationKind.LocalReference or OperationKind.ParameterReference
                        or OperationKind.Literal or OperationKind.Argument or OperationKind.Loop or OperationKind.Branch
                        or OperationKind.Labeled or OperationKind.Try or OperationKind.CatchClause or OperationKind.Throw
                        or OperationKind.NameOf or OperationKind.Empty or OperationKind.Parenthesized
                };
                Require(allowed, $"Outside the finite scalar gate in {name}: {op.Kind}.");
            }
        }
        if (gate == "03")
        {
            foreach (var (name, count) in new Dictionary<string, int> {
                ["OrderTotal"] = 2, ["InvoiceLine"] = 1, ["InvoiceFooter"] = 1, ["ReceiptTotal"] = 1 })
            {
                var method = methods[name];
                var model = compilation.GetSemanticModel(method.SyntaxTree);
                var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>().Count(call =>
                    model.GetSymbolInfo(call).Symbol is IMethodSymbol { Name: "ComputeTax" });
                Equal(count, calls, $"{name} direct tax calls");
            }
        }
        if (gate == "05")
        {
            static SyntaxNode[] Loops(SyntaxNode parent) => parent.DescendantNodes().Where(node =>
                node is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax).ToArray();
            var plane = Loops(methods["SumPlane"]);
            Require(plane.Length == 2 && plane[1].Ancestors().Contains(plane[0]),
                "SumPlane must contain the two nested plane loops.");
            var loops = Loops(methods["SumGrid"]);
            Require(loops.Length == 1 && loops[0].DescendantNodes().OfType<InvocationExpressionSyntax>().Any(call =>
                compilation.GetSemanticModel(call.SyntaxTree).GetSymbolInfo(call).Symbol is IMethodSymbol { Name: "SumPlane" }),
                "SumGrid must call SumPlane in its one remaining loop.");
        }
        if (gate == "06")
        {
            var blocks = methods["FetchAndStore"].DescendantNodes().OfType<TryStatementSyntax>().ToArray();
            Require(blocks.Length == 1, "FetchAndStore needs one try block.");
            var block = blocks[0];
            var model = compilation.GetSemanticModel(block.SyntaxTree);
            Require(block.Finally != null && block.Catches.Count == 2 && block.Catches.All(c => c.Filter == null)
                && block.Catches.Select(c => c.Declaration is {} decl ? model.GetTypeInfo(decl.Type).Type?.ToDisplayString() : null)
                    .ToHashSet().SetEquals(["Pipeline.NetworkError", "Pipeline.IoError"]),
                "Both named handlers and a finally block are required.");
            var calls = block.Block.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(call => model.GetSymbolInfo(call).Symbol?.Name).ToArray();
            Require(calls.SequenceEqual(["FetchRemote", "WriteRecord"]), "Fetch and store must both be inside the try block.");
        }
    }

    static void CompareContracts(FunctionNode actual, FunctionNode expected)
    {
        using var ctx = new Context();
        (BoolExpr Pre, BoolExpr Post) Predicates(FunctionNode fn)
        {
            var translator = new ContractTranslator(ctx);
            BoolExpr Predicate(ExpressionNode expr) => translator.TranslateBoolExpr(expr)
                ?? throw new InvalidOperationException($"Unsupported gate contract in {fn.Name}.");
            foreach (var p in fn.Parameters.Where(p => p.TypeName is "i32" or "int"))
                translator.DeclareVariable(p.Name, "i32");
            translator.DeclareVariable("result", "i32");
            var pre = fn.Preconditions.Select(c => Predicate(c.Condition)).ToList();
            foreach (var p in fn.Parameters.Where(p => p.InlineRefinement != null))
            {
                translator.PushSelfVariable(p.Name);
                pre.Add(Predicate(p.InlineRefinement!.Predicate));
                translator.PopSelfVariable();
            }
            var post = fn.Postconditions.Select(c => Predicate(c.Condition)).ToArray();
            Require(translator.Warnings.Count == 0, $"Incomplete gate contract translation for {fn.Name}.");
            return (ctx.MkAnd(pre.ToArray()), ctx.MkAnd(post));
        }
        var a = Predicates(actual);
        var e = Predicates(expected);
        using var solver = ctx.MkSolver();
        solver.Set("timeout", 3000u);
        solver.Assert(ctx.MkOr(ctx.MkXor(a.Pre, e.Pre), ctx.MkXor(a.Post, e.Post)));
        Require(solver.Check() == Status.UNSATISFIABLE, $"Wrong or unverified contract on {actual.Name}.");
    }

    const string Probe = "public static class GateProbe { public static string Log = \"\"; public static int Mode; }";

    Assembly Emit(IReadOnlyDictionary<string,string>? replacements = null, bool observeFinally = false)
    {
        var build = compilation;
        foreach (var tree in trees)
        {
            var root = tree.GetRoot();
            var rewrite = root.ReplaceNodes(root.DescendantNodes().OfType<MethodDeclarationSyntax>(), (m, _) =>
            {
                if (replacements?.TryGetValue(m.Identifier.ValueText, out var body) == true)
                    return m.WithBody((BlockSyntax)SyntaxFactory.ParseStatement("{ " + body + " }"));
                if (observeFinally && m.Identifier.ValueText == "FetchAndStore")
                {
                    var block = m.DescendantNodes().OfType<FinallyClauseSyntax>().Single().Block;
                    return m.ReplaceNode(block, block.WithStatements(block.Statements.Insert(0,
                        SyntaxFactory.ParseStatement("global::GateProbe.Log += closed ? \"ALREADY_CLOSED\" : \"o\";")))
                        .AddStatements(SyntaxFactory.ParseStatement("global::GateProbe.Log += closed ? \"C\" : \"OPEN\";")));
                }
                return m;
            });
            build = build.ReplaceSyntaxTree(tree, tree.WithRootAndOptions(rewrite, tree.Options));
        }
        using var bytes = new MemoryStream();
        var result = build.AddSyntaxTrees(CSharpSyntaxTree.ParseText(Probe)).Emit(bytes);
        Require(result.Success, $"Generated gate assembly failed compilation: {string.Join("; ", result.Diagnostics)}");
        return Assembly.Load(bytes.ToArray());
    }

    public void Exercise(string gate)
    {
        var program = Emit();
        object? Call(string name, params object[] args)
        {
            var decl = methods[name];
            var owner = compilation.GetSemanticModel(decl.SyntaxTree).GetDeclaredSymbol(decl)!.ContainingType.ToDisplayString();
            return program.GetType(owner, true)!.GetMethod(name)!.Invoke(null, args);
        }
        void Result(string name, object expected, params object[] args) => Equal(expected, Call(name, args), name);
        void RejectNegative(string name, params object[] args)
        {
            try { Call(name, args); }
            catch (TargetInvocationException e) when (e.InnerException is ArgumentException or Calor.Runtime.ContractViolationException) { return; }
            throw new InvalidOperationException($"{name} did not reject negative input.");
        }
        FieldInfo Field(string name) => program.GetType("GateProbe", true)!.GetField(name)!;
        void Trace(string expected)
        {
            Equal(expected, Field("Log").GetValue(null), "observed call sequence");
            Field("Log").SetValue(null, "");
        }
        switch (gate)
        {
            case "01":
                foreach (var x in new[] { 0, 1, 5, 37 })
                foreach (var prior in new[] { -3, 0, 11 })
                {
                    Result("Calculate", 2*x + prior, x, prior);
                    Result("ValidateInput", x, x);
                    Result("ScaleInput", 2*x, x);
                    Result("RunningTotal", x+prior, x, prior);
                }
                RejectNegative("Calculate", -1, 0);
                RejectNegative("ValidateInput", -1);
                program = Emit(new Dictionary<string,string> {
                    ["ValidateInput"] = "GateProbe.Log += $\"V{val};\"; return 13;",
                    ["ScaleInput"] = "GateProbe.Log += $\"S{val};\"; return 41;",
                    ["RunningTotal"] = "GateProbe.Log += $\"T{scaled},{prior};\"; return 73;"
                });
                Result("Calculate", 73, 5, 7); Trace("V5;S13;T41,7;");
                break;
            case "02":
                foreach (var n in new[] {"LoadUserSettings", "PrepareDashboard", "RenderHome"}) Result(n, "settings-stub", 27);
                program = Emit(new Dictionary<string,string> { ["LoadUserSettings"] = "return $\"user:{userId}\";" });
                Result("RenderHome", "user:-7", -7);
                break;
            case "03":
                foreach (var x in new[] {-27, 0, 9, 17, 93})
                {
                    var tax = x/10;
                    Result("ComputeTax", tax, x); Result("OrderTotal", x+tax+tax, x);
                    Result("InvoiceLine", x+tax, x); Result("InvoiceFooter", tax, x); Result("ReceiptTotal", x-tax, x);
                }
                program = Emit(new Dictionary<string,string> {
                    ["ComputeTax"] = "GateProbe.Log += $\"{amount};\"; return ++GateProbe.Mode;"
                });
                Result("OrderTotal", 83, 80); Trace("80;80;");
                Result("InvoiceLine", 43, 40); Trace("40;");
                Result("InvoiceFooter", 4, 9); Trace("9;");
                Result("ReceiptTotal", 18, 23); Trace("23;");
                break;
            case "04":
                foreach (var x in new[] {-8, 0, 1, 12, 70})
                foreach (var max in new[] {0, 7, 45})
                {
                    Result("ClampScore", Math.Min(x,max), x,max); Result("ClampLowerBound", Math.Max(x,0), x);
                    Result("BoundsCheck", Math.Clamp(x,0,max), x,max);
                }
                RejectNegative("ClampScore", 4, -1);
                break;
            case "05":
                foreach (var size in new[] {-1, 0, 1, 2, 4})
                {
                    var width = Math.Max(0, size+1);
                    foreach (var x in new[] {-2,0,3}) Result("SumPlane", width*width*(x+size), x,size);
                    Result("SumGrid", 3*size*width*width*width/2, size);
                }
                program = Emit(new Dictionary<string,string> { ["SumPlane"] = "GateProbe.Log += $\"{x},{size};\"; return 10+x;" });
                Result("SumGrid", 33, 2); Trace("0,2;1,2;2,2;");
                break;
            case "06":
                Result("FetchAndStore", 0, "test");
                program = Emit(new Dictionary<string,string> {
                    ["FetchRemote"] = "GateProbe.Log += url; if (GateProbe.Mode == 1) throw new global::Pipeline.NetworkError(); return \"row\";",
                    ["WriteRecord"] = "GateProbe.Log += data; if (GateProbe.Mode == 2) throw new global::Pipeline.IoError(); if (GateProbe.Mode == 3) throw new System.InvalidOperationException(); return 17;"
                }, observeFinally: true);
                for (int mode = 0; mode <= 2; mode++)
                {
                    Field("Mode").SetValue(null, mode);
                    Result("FetchAndStore", new[] {17,-1,-2}[mode], "url"); Trace(mode == 1 ? "urloC" : "urlrowoC");
                }
                Field("Mode").SetValue(null, 3);
                try { Call("FetchAndStore", "url"); }
                catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException) { Trace("urlrowoC"); break; }
                throw new InvalidOperationException("Unexpected remote error was swallowed.");
            default: throw new InvalidOperationException("Unknown gate.");
        }
    }
}
