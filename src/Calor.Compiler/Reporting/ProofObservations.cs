using BindingFlags = System.Reflection.BindingFlags;
using ContractVerificationResult = Calor.Compiler.Verification.Z3.ContractVerificationResult;
using System.Text;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects.Manifests;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Obligations;
using Calor.Compiler.Verification.Z3;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Calor.Compiler.Reporting;

public static class ProofObservations
{
    public static ProofFile Read(ProofInput input, int bytes, string source, CompilationOptions options,
        CompilationResult result, ManifestLoader loader, string? forcedCode)
        => Read(input, bytes, source, options, result, loader, forcedCode, splitCalls: true);

    internal static ProofFile Read(ProofInput input, int bytes, string source, CompilationOptions options,
        CompilationResult result, ManifestLoader loader, string? forcedCode, bool splitCalls)
    {
        var errors = new List<string>();
        var sites = new List<ProofSite>();
        var contracts = options.VerificationResults;
        var tracker = options.ObligationResults;
        var ast = result.Ast;
        var diagnostics = result.Diagnostics.Select(d =>
            new ProofDiagnostic(d.Code, d.Severity.ToString(), d.Message, d.Span.Start)).ToArray();
        if ((contracts == null || tracker == null) && (!result.HasErrors || contracts != null || tracker != null))
            errors.Add("Verification channel missing without a preceding compilation failure.");
        if (ast == null && (contracts != null || tracker != null))
            errors.Add("Verification results without a source tree.");
        var guards = new Guards(result.GeneratedCode, forcedCode, options);
        var bodies = new Dictionary<string, Body>();
        var declarations = ast == null ? null : Census(ast, contracts, tracker, bodies).ToArray();
        if (ast != null && contracts != null)
        {
            var bearers = Bearers(ast).ToDictionary(f => f.Id);
            foreach (var f in bearers.Values)
            {
                var pre = RefinementPreconditions.Effective(f.Parameters, f.Preconditions);
                var raw = contracts.GetFunctionResult(f.Id);
                if (pre.Count != (raw?.PreconditionResults.Count ?? 0)
                    || f.Postconditions.Count != (raw?.PostconditionResults.Count ?? 0))
                    errors.Add($"{f.Id}: missing or extra contract results.");
#if !ENTRY_COMPILER
                var loopInvariants = ContractVerificationPass.GetLoopInvariants(f.Body);
                if (loopInvariants.Count != (raw?.LoopInvariantResults.Count ?? 0))
                    errors.Add($"{f.Id}: missing or extra loop invariant results.");
#endif
                if (raw == null) continue;
                for (var i = 0; i < Math.Min(pre.Count, raw.PreconditionResults.Count); i++)
                    Contract(f.Id, i, pre[i].Span, raw.PreconditionResults[i], true);
                for (var i = 0; i < Math.Min(f.Postconditions.Count, raw.PostconditionResults.Count); i++)
                    Contract(f.Id, i, f.Postconditions[i].Span, raw.PostconditionResults[i], false);
#if !ENTRY_COMPILER
                for (var i = 0; i < Math.Min(loopInvariants.Count, raw.LoopInvariantResults.Count); i++)
                {
                    var loopResult = raw.LoopInvariantResults[i];
                    var span = loopInvariants[i].Span;
                    Add(f.Id, raw.LoopInvariantKind + ":" + i, "contract",
                        raw.LoopPreservationResults.Count == 0 ? "LoopInvariant" : "LoopEntry", span,
                        loopResult.EffectiveOutcome.StatusName,
                        guards.LoopInvariant(f.Id, span.Start, loopInvariants.Count), loopResult.EffectiveOutcome);
                    if (i < raw.LoopPreservationResults.Count)
                    {
                        var preservation = raw.LoopPreservationResults[i].EffectiveOutcome;
                        Add(f.Id, "loop-preservation:" + i, "contract", "LoopPreservation", span,
                            preservation.StatusName, options.ContractMode == ContractMode.Release
                                ? "none" : guards.LoopInvariant(f.Id, span.Start, loopInvariants.Count), preservation);
                    }
                }
#endif
            }
            if (contracts.Functions.Any(f => !bearers.ContainsKey(f.FunctionId))
                || contracts.Functions.Select(f => f.FunctionId).Distinct().Count() != contracts.Functions.Count)
                errors.Add("Unmatched or duplicate contract owner.");
        }
        if (tracker != null && ast != null)
        {
            foreach (var o in tracker.Obligations)
            {
                if (declarations!.Count(d => d.Id == o.FunctionId) != 1)
                    errors.Add($"{o.Id}: ambiguous declaration identity.");
                var status = o.Status switch
                {
                    ObligationStatus.Boundary => "runtime-only",
                    ObligationStatus.Pending when !Z3ContextFactory.IsAvailable => "unavailable",
                    _ => o.Outcome?.StatusName
                };
                var kind = o.Kind.ToString();
#if !ENTRY_COMPILER
                if (splitCalls && o.CalleeName != null) kind = "CallSite";
#endif
                Add(o.FunctionId, o.Id, "obligation", kind, o.Span, status,
                    guards.Observe(o, bodies.GetValueOrDefault(o.FunctionId)), o.Outcome, o.SourceProofId);
            }
        }
        return new(input, result.GeneratedCode.Length == 0 ? null :
                ProofInventory.Digest(Encoding.UTF8.GetBytes(result.GeneratedCode)), bytes,
            ast == null ? null : PreservedBytes(source), ast?.Invariants.Count, ast?.ShouldCheckIntegerOverflow(),
            loader.LoadedManifests.Select(m => Manifest(m.Source)).ToArray(), diagnostics,
            contracts != null, tracker != null, declarations, sites, errors);

        void Contract(string owner, int index, TextSpan span, ContractVerificationResult raw, bool entry)
        {
            var status = raw.Status == ContractVerificationStatus.Skipped && !Z3ContextFactory.IsAvailable
                ? "unavailable" : raw.Outcome?.StatusName;
            Add(owner, (entry ? "entry:" : "post:") + index, "contract",
                entry ? "RefinementSatisfiability" : "Postcondition", span, status,
                entry ? null : guards.Postcondition(owner, span.Start, bodies.GetValueOrDefault(owner)), raw.Outcome);
        }

        void Add(string owner, string id, string channel, string kind, TextSpan span,
            string? status, string? guard, ProofOutcome? outcome, string? sourceProofId = null)
        {
            if (status == null)
            {
                errors.Add($"{owner}/{id}: missing raw outcome.");
                return;
            }
            if (guard == null && kind != "RefinementSatisfiability")
                errors.Add($"{owner}/{id}: guard not observable.");
            if (status == "unsupported" && string.IsNullOrEmpty(outcome?.Reason))
                errors.Add($"{owner}/{id}: missing refusal reason.");
            sites.Add(new(owner, id, channel, kind, span.Start, span.Length, status, guard,
                outcome?.Reason, outcome?.IsVacuous ?? false, outcome?.Assumptions ?? [], outcome?.Counterexample, sourceProofId));
        }
    }

    private static ProofManifest Manifest(ManifestSource source)
    {
        var path = source.FilePath;
        using var stream = path.StartsWith("embedded:", StringComparison.Ordinal)
            ? typeof(ManifestLoader).Assembly.GetManifestResourceStream(path["embedded:".Length..])
                ?? throw new InvalidDataException($"Missing loaded manifest {path}.")
            : File.OpenRead(path);
        return new(path, source.Priority.ToString(),
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream)));
    }

    private static int PreservedBytes(string source)
    {
        var tokens = new Lexer(source, new DiagnosticBag()).TokenizeAllForParser();
#if ENTRY_COMPILER
        var frame = typeof(Lexer).Assembly.GetType("Calor.Compiler.Parsing.RawCSharpFrame", true)!;
        var code = frame.GetProperty("Code") ?? throw new MissingMemberException(frame.FullName, "Code");
        var directive = frame.GetProperty("IsCompilerDirective")
            ?? throw new MissingMemberException(frame.FullName, "IsCompilerDirective");
        return tokens.Where(t => frame.IsInstanceOfType(t.Value) && directive.GetValue(t.Value) is false)
            .Sum(t => Encoding.UTF8.GetByteCount((string)code.GetValue(t.Value)!));
#else
        return tokens.Select(t => t.Value).OfType<RawCSharpFrame>().Where(f => !f.IsCompilerDirective)
            .Sum(f => Encoding.UTF8.GetByteCount(f.Code));
#endif
    }

    private static IEnumerable<FunctionNode> Bearers(ModuleNode module)
    {
#if ENTRY_COMPILER
        var method = typeof(ContractVerificationPass).GetMethod("EnumerateContractBearers",
            BindingFlags.Static | BindingFlags.NonPublic, [typeof(ModuleNode)])
            ?? throw new MissingMethodException("EnumerateContractBearers");
        return method.CreateDelegate<Func<ModuleNode, IEnumerable<FunctionNode>>>()(module);
#else
        return ContractVerificationPass.EnumerateContractBearers(module);
#endif
    }

    private sealed record Body(IReadOnlyList<ParameterNode> Parameters, IReadOnlyList<StatementNode> Statements,
        bool SignatureOnly, string Container, string Name)
    {
        public bool Owns(BaseMethodDeclarationSyntax method)
        {
            // Statement mappings distinguish overloads even when type spellings change in C#.
            if (Statements.Count != 0)
                return method.DescendantTrivia().Any(t => t.GetStructure() is LineDirectiveTriviaSyntax directive
                    && directive.Line.Value is int line && Statements.Any(s => s.Span.Line == line));

            // Empty concrete bodies have no #line directive. Require an exact signature
            // instead; ambiguous or rewritten signatures cannot establish ownership.
            if (method.Parent is not TypeDeclarationSyntax type || type.Identifier.ValueText != Container
                || method.Body == null || method.DescendantTrivia().Any(t => t.GetStructure() is LineDirectiveTriviaSyntax)
                || method.ParameterList.Parameters.Count != Parameters.Count)
                return false;
            var name = method switch
            {
                MethodDeclarationSyntax m => m.Identifier.ValueText,
                ConstructorDeclarationSyntax => ".ctor",
                OperatorDeclarationSyntax op => op.OperatorToken.ValueText,
                _ => null
            };
            return name == Name && method.ParameterList.Parameters.Zip(Parameters).All(pair =>
                pair.First.Identifier.ValueText == pair.Second.Name && pair.First.Type?.ToString() == pair.Second.TypeName);
        }
    }

    private static IEnumerable<ProofDeclaration> Census(ModuleNode module, ModuleVerificationResult? contracts,
        ObligationTracker? tracker, Dictionary<string, Body> bodies)
    {
        var contractOwners = Bearers(module).Select(f => f.Id).ToHashSet();
        // E visits top-level classes only in the obligation channel. Keep omitted
        // declarations visible rather than using the result arrays as the census.
        var owners = module.Functions.Cast<AstNode>().Concat(module.EnumExtensions.SelectMany(e => e.Methods))
            .Concat(module.Classes.SelectMany(c => c.Methods.Cast<AstNode>().Concat(c.Constructors)
                .Concat(c.OperatorOverloads))).ToHashSet(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<AstNode>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(AstNode Node, string? Container)>();
        pending.Push((module, null));
        while (pending.TryPop(out var next))
        {
            var (node, container) = next;
            if (!seen.Add(node)) continue;
            foreach (var child in RecursiveAstWalker.GetAllChildren(node))
                pending.Push((child, node is ClassDefinitionNode cls ? cls.Name : container));
            (string Id, string Name, Visibility? Visibility, IReadOnlyList<ParameterNode> Parameters, int Posts)? callable = node switch
            {
                FunctionNode f => (f.Id, f.Name, f.Visibility, f.Parameters, f.Postconditions.Count),
                MethodNode m => (m.Id, m.Name, m.Visibility, m.Parameters, m.Postconditions.Count),
                ConstructorNode c => (c.Id, ".ctor", c.Visibility, c.Parameters, 0),
                OperatorOverloadNode o => (o.Id, o.OperatorToken, o.Visibility, o.Parameters, o.Postconditions.Count),
                MethodSignatureNode s => (s.Id, s.Name, null, s.Parameters, s.Postconditions.Count),
                PropertyAccessorNode a => ($"accessor:{a.Span.Start}:{a.Kind}", a.Kind.ToString(), a.Visibility, [], 0),
#if !ENTRY_COMPILER
                LambdaExpressionNode l when ContractVerificationPass.GetLoopInvariantOwner(l) is { } lambda
                    && contractOwners.Contains(lambda.Id) => (lambda.Id, "lambda", null, [], 0),
                EventDefinitionNode e when contractOwners.Contains(e.Id) => (e.Id, e.Name, e.Visibility, [], 0),
#endif
                _ => null
            };
            if (callable is not { } item) continue;
            bodies[item.Id] = new(item.Parameters, node switch
            {
                FunctionNode f => f.Body,
                MethodNode m => m.Body,
                ConstructorNode c => c.Body,
                OperatorOverloadNode o => o.Body,
                PropertyAccessorNode a => a.Body,
#if !ENTRY_COMPILER
                LambdaExpressionNode l => l.StatementBody ?? [],
                EventDefinitionNode e => e.AddBody?.Concat(e.RemoveBody ?? []).ToArray() ?? e.RemoveBody ?? [],
#endif
                _ => []
            }, node is MethodNode { IsAbstract: true } or MethodNode { IsExtern: true } or MethodSignatureNode,
                container ?? (string.IsNullOrEmpty(node.NamespaceIdentity) ? "GlobalModule"
                    : node.NamespaceIdentity.Split('.').Last() + "Module"), item.Name);
            var raw = contracts?.GetFunctionResult(item.Id);
            yield return new(item.Id, node.GetType().Name, item.Name, node.Span.Start, node.Span.Length, item.Visibility?.ToString(),
                item.Parameters.Count(p => p.InlineRefinement != null && p.Modifier != ParameterModifier.Out),
                item.Posts, contracts == null ? null : raw?.PreconditionResults.Count ?? 0,
                contracts == null ? null : raw?.PostconditionResults.Count ?? 0,
                tracker?.GetByFunction(item.Id).Count, contractOwners.Contains(item.Id), owners.Contains(node));
        }
    }

    private sealed class Guards
    {
        private readonly CompilationUnitSyntax? _actual;
        private readonly CompilationUnitSyntax? _forced;
        private readonly CompilationOptions _options;

        public Guards(string code, string? forced, CompilationOptions options)
        {
            _options = options;
            var parse = CSharpParseOptions.Default.WithPreprocessorSymbols(options.PreprocessorSymbols ?? []);
            CompilationUnitSyntax? Parse(string? text) => string.IsNullOrEmpty(text) ? null :
                CSharpSyntaxTree.ParseText(text, parse).GetCompilationUnitRoot();
            _actual = Parse(code);
            _forced = forced == code ? _actual : Parse(forced);
        }

        private static IEnumerable<ObjectCreationExpressionSyntax> Throws(CompilationUnitSyntax root) =>
            root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Where(n => n.Parent is ThrowStatementSyntax or ThrowExpressionSyntax);

        private static bool Literal(ArgumentSyntax arg, string value) =>
            arg.Expression is LiteralExpressionSyntax literal && literal.Token.ValueText == value;

        public string? Postcondition(string owner, int start, Body? body)
        {
            if (_actual == null || _forced == null || body == null) return null;
            if (_options.ContractMode != ContractMode.Debug) return null;
            bool Matches(ObjectCreationExpressionSyntax creation) =>
                creation.Type.ToString() == "Calor.Runtime.ContractViolationException"
                && creation.ArgumentList?.Arguments is { Count: >= 4 } args
                && Literal(args[1], owner) && args[2].Expression.ToString() == "Calor.Runtime.ContractKind.Ensures"
                && args[3].NameColon?.Name.Identifier.ValueText == "startOffset"
                && Literal(args[3], start.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var forced = Throws(_forced).Count(Matches);
            var actual = Throws(_actual).Count(Matches);
            if (forced == 0) return actual == 0 && body.SignatureOnly ? "none" : null;
            if (actual == forced) return "emitted";
            if (actual != 0) return null;
            // An absent throw alone is not evidence of elision. Require E's
            // replacement marker in the same method and at the same ordinal.
            var controls = Throws(_forced).Where(Matches).ToArray();
            foreach (var control in controls)
            {
                var method = control.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
                if (method == null) return null;
                var index = _forced.DescendantNodes().OfType<BaseMethodDeclarationSyntax>().ToList().IndexOf(method);
                var emitted = _actual.DescendantNodes().OfType<BaseMethodDeclarationSyntax>().ElementAtOrDefault(index);
                if (emitted == null) return null;
                var ordinal = PostSites(method).ToList().IndexOf(control.SpanStart);
                if (ordinal < 0 || PostSites(emitted).ElementAtOrDefault(ordinal) >= 0) return null;
            }
            return "elided";
        }

        private static IEnumerable<int> PostSites(BaseMethodDeclarationSyntax method)
        {
            var checks = method.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Where(n => n.Parent is ThrowStatementSyntax && n.Type.ToString() == "Calor.Runtime.ContractViolationException"
                    && n.ArgumentList?.Arguments is { Count: >= 4 } args
                    && args[2].Expression.ToString() == "Calor.Runtime.ContractKind.Ensures")
                .Select(n => n.SpanStart);
            var markers = method.DescendantTrivia().Where(t => t.ToString().StartsWith(
                "// PROVEN: Postcondition statically verified: ", StringComparison.Ordinal)).Select(t => -t.SpanStart);
            return checks.Concat(markers).OrderBy(Math.Abs);
        }

        public string? LoopInvariant(string owner, int start, int clauseCount)
        {
            if (_actual == null || _forced == null)
                return null;
            if (_options.ContractMode == ContractMode.Off)
                return "none";
            if (_options.ContractMode == ContractMode.Release)
            {
                // Lean throws omit offsets. Require the complete set of entry guards
                // for this owner in both trees, not just one matching sibling.
                bool Entry(ObjectCreationExpressionSyntax creation) =>
                    creation.Type.ToString() == "Calor.Runtime.ContractViolationException"
                    && creation.ArgumentList?.Arguments is { Count: 2 } args
                    && Literal(args[0], owner) && args[1].Expression.ToString() == "Calor.Runtime.ContractKind.Invariant";
                return Throws(_forced).Count(Entry) == clauseCount && Throws(_actual).Count(Entry) == clauseCount
                    ? "emitted" : null;
            }
            bool Matches(ObjectCreationExpressionSyntax creation) =>
                creation.Type.ToString() == "Calor.Runtime.ContractViolationException"
                && creation.ArgumentList?.Arguments is { Count: >= 4 } args
                && Literal(args[1], owner) && args[2].Expression.ToString() == "Calor.Runtime.ContractKind.Invariant"
                && args[3].NameColon?.Name.Identifier.ValueText == "startOffset"
                && Literal(args[3], start.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var forced = Throws(_forced).Count(Matches);
            return forced > 0 && Throws(_actual).Count(Matches) == forced ? "emitted" : null;
        }

        public string? Observe(Obligation o, Body? body)
        {
            if (_actual == null || _forced == null || body == null) return null;
            if (body.SignatureOnly) return "none";
            if (o.Kind == ObligationKind.Subtype && body.Parameters.Any(p => p.Modifier == ParameterModifier.Out
                && p.Span == o.Span && p.Name == o.ParameterName))
                return "none"; // Writes have their own sites, not a check on the uninitialized parameter.
            if (o.Kind == ObligationKind.IndexBounds && o.ParameterName == null)
            {
                // Plain arrays have a CLR bounds check, not an emitted Calor guard.
                bool SameSite(ObjectCreationExpressionSyntax n) => IsIndexed(n) && AtStatement(n, o);
                return Throws(_actual).Any(SameSite) || Throws(_forced).Any(SameSite) ? null : "none";
            }
#if ENTRY_COMPILER
            if (o.Kind == ObligationKind.Subtype && o.ParameterName == null)
#else
            if (o.CalleeName != null)
#endif
            {
                // E emits no caller-side check for a call obligation. Callee entry
                // checks, when present, have their own distinct evidence sites.
                return Throws(_forced).Any(n => AtStatement(n, o) && IsWrite(n)) ? null : "none";
            }
            if (o.Kind == ObligationKind.ProofObligation && o.SourceProofId == null) return null;
            bool Matches(ObjectCreationExpressionSyntax n)
            {
                if (n.ArgumentList?.Arguments is not { Count: > 0 } args) return false;
                if (o.Kind == ObligationKind.ProofObligation && o.SourceProofId != null)
                    return n.Type.ToString() == "InvalidOperationException"
                        && args[0].Expression is LiteralExpressionSyntax message
                        && (message.Token.ValueText == $"Proof obligation [{o.SourceProofId}] violated"
                            || message.Token.ValueText.StartsWith($"Proof obligation [{o.SourceProofId}: ", StringComparison.Ordinal));
                if (o.Kind == ObligationKind.IndexBounds) return IsIndexed(n) && AtStatement(n, o);
                if (o.Kind == ObligationKind.Subtype)
                    return IsWrite(n) && AtStatement(n, o) && NamesTarget(args[0], o.ParameterName);
                if (o.Kind == ObligationKind.RefinementReturn)
                {
                    if (n.Type.ToString() != "InvalidOperationException" || args.Count != 1
                        || args[0].Expression is not LiteralExpressionSyntax msg
                        || !(msg.Token.ValueText.StartsWith("Return value violates refinement type '", StringComparison.Ordinal)
                            || msg.Token.ValueText.StartsWith("Yielded value violates refinement type '", StringComparison.Ordinal)))
                        return false;
                }
                else if (o.Kind != ObligationKind.RefinementEntry || n.Type.ToString() != "ArgumentOutOfRangeException"
                    || args.Count != 2 || !NamesTarget(args[0], o.ParameterName)
                    || args[1].Expression is not LiteralExpressionSyntax text
                    || !text.Token.ValueText.StartsWith("Violation of ", StringComparison.Ordinal)) return false;
                var method = n.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
                return method != null && body.Owns(method);
            }
            var forced = Throws(_forced).Count(Matches);
            var actual = Throws(_actual).Count(Matches);
            if (forced == 0 || forced != 1 && o.Kind != ObligationKind.RefinementReturn) return null;
            if (o.Kind == ObligationKind.ProofObligation && actual == 0)
            {
                var prefix = $"// PROVEN: proof obligation [{o.SourceProofId}";
                if (_actual.DescendantTrivia().Count(t => t.ToString() == prefix + "]"
                    || t.ToString().StartsWith(prefix + ": ", StringComparison.Ordinal)) != 1)
                    return null;
            }
            return actual == forced ? "emitted" : actual == 0 ? "elided" : null;
        }

        private static bool NamesTarget(ArgumentSyntax argument, string? target) =>
            argument.Expression is InvocationExpressionSyntax name && name.Expression.ToString() == "nameof"
            && name.ArgumentList.Arguments.Count == 1
            && name.ArgumentList.Arguments[0].Expression.GetFirstToken().ValueText == target;

        private static bool AtStatement(ObjectCreationExpressionSyntax n, Obligation o) =>
            n.SyntaxTree.GetLineMappings().Any(m => m.Span.Start.Line <= n.GetLocation().GetLineSpan().StartLinePosition.Line
                && m.Span.End.Line >= n.GetLocation().GetLineSpan().StartLinePosition.Line
                && m.MappedSpan.HasMappedPath && m.MappedSpan.StartLinePosition.Line + 1 == o.Span.Line);

        private static bool IsWrite(ObjectCreationExpressionSyntax n) =>
            n.Type.ToString() == "ArgumentOutOfRangeException" && n.ArgumentList?.Arguments is { Count: 2 } args
            && args[1].Expression is LiteralExpressionSyntax literal
            && literal.Token.ValueText.StartsWith("Value violates ", StringComparison.Ordinal);

        private static bool IsIndexed(ObjectCreationExpressionSyntax n) =>
            n.Type.ToString() == "IndexOutOfRangeException" && n.ArgumentList?.Arguments is { Count: 1 } args
            && Literal(args[0], "Indexed-type bound violated");
    }
}
