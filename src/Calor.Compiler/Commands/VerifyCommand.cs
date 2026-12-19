using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Effects.Manifests;
using Calor.Compiler.Ids;
using Calor.Compiler.Init;
using Calor.Compiler.Parsing;
using Calor.Compiler.Reporting;
using Calor.Compiler.Telemetry;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Obligations;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;

namespace Calor.Compiler.Commands;

/// <summary>
/// CLI command for verifying contracts with Z3 SMT solver.
/// JSON output is the shared diagnostic envelope (schema v1.1,
/// docs/cli/envelope-schema.md): compiler diagnostics aggregated at the top
/// level with declarationId + verification payloads, and the verify-specific
/// per-file/per-contract report under <c>data</c> using the closed five-status
/// vocabulary (proven|refuted|unknown|timeout|unsupported).
/// </summary>
public static class VerifyCommand
{
    public static Command Create()
    {
        var inputArgument = new Argument<FileInfo[]>("files")
        {
            Description = "The Calor source file(s) to verify",
            Arity = ArgumentArity.OneOrMore
        };

        var formatOption = new Option<string>("--format", "-f")
        {
            Description = "Output format: text or json",
            DefaultValueFactory = _ => "text"
        };

        var outputOption = new Option<FileInfo?>("--output", "-o")
        {
            Description = "Output file (stdout if not specified)"
        };

        var verboseOption = new Option<bool>("--verbose", "-v")
        {
            Description = "Enable verbose output with detailed verification info"
        };

        var timeoutOption = new Option<int>("--timeout", "-t")
        {
            Description = "Z3 solver timeout per contract in milliseconds (default: 5000)",
            DefaultValueFactory = _ => (int)VerificationOptions.DefaultTimeoutMs
        };
        timeoutOption.Validators.Add(result =>
        {
            var value = result.GetValueOrDefault<int>();
            if (value <= 0)
            {
                result.AddError("Timeout must be a positive integer");
            }
        });

        var noCacheOption = new Option<bool>("--no-cache")
        {
            Description = "Disable verification result caching"
        };

        var clearCacheOption = new Option<bool>("--clear-cache")
        {
            Description = "Clear verification cache before verifying"
        };
        var noImplicitSystemOption = new Option<bool>("--no-implicit-system")
        {
            Description = "Validate without the implicit System project import"
        };

        var weakeningOption = new Option<string?>("--weakening-check")
        {
            Description = "M-G4 mode (gates doc Annex A-1.3): with exactly two input files "
                + "(frozen, final), mechanically decide whether the named declaration's "
                + "requires/=> conjunction was weakened — prints a JSON verdict, exit 0"
        };
        var obligationsOption = new Option<bool>("--obligations")
        {
            Description = "Report contracts and tracker obligations without writing C#"
        };
        var strictOption = new Option<bool>("--strict")
        {
            Description = "With --obligations, exit 3 for incomplete conditional normal-return verification"
        };

        var command = new Command("verify", "Verify contracts in Calor files using Z3 SMT solver")
        {
            inputArgument,
            formatOption,
            outputOption,
            verboseOption,
            timeoutOption,
            noCacheOption,
            clearCacheOption,
            noImplicitSystemOption,
            weakeningOption,
            obligationsOption,
            strictOption
        };

        // Exit code returned from the action: a code parked only on
        // Environment.ExitCode is overwritten by Main's InvokeAsync return.
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var weakeningDeclaration = parseResult.GetValue(weakeningOption);
            var obligations = parseResult.GetValue(obligationsOption);
            var strict = parseResult.GetValue(strictOption);
            if (strict && !obligations)
            {
                Console.Error.WriteLine("--strict requires --obligations.");
                return 2;
            }
            if (obligations && weakeningDeclaration != null)
            {
                Console.Error.WriteLine("--obligations cannot be combined with --weakening-check.");
                return 2;
            }
            if (weakeningDeclaration != null)
            {
                return ExecuteWeakeningCheck(
                    parseResult.GetValue(inputArgument)!,
                    weakeningDeclaration,
                    (uint)parseResult.GetValue(timeoutOption));
            }

            return await ExecuteAsync(
                parseResult.GetValue(inputArgument)!,
                parseResult.GetValue(formatOption) ?? "text",
                parseResult.GetValue(outputOption),
                parseResult.GetValue(verboseOption),
                parseResult.GetValue(timeoutOption),
                parseResult.GetValue(noCacheOption),
                parseResult.GetValue(clearCacheOption),
                !parseResult.GetValue(noImplicitSystemOption), obligations, strict);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        FileInfo[] files,
        string format,
        FileInfo? output,
        bool verbose,
        int timeout,
        bool noCache,
        bool clearCache,
        bool includeImplicitSystemUsing, bool obligations, bool strict)
    {
        var telemetry = CalorTelemetry.IsInitialized ? CalorTelemetry.Instance : null;
        telemetry?.SetCommand("verify");
        if (telemetry != null && files.Length > 0)
        {
            var discovered = CalorConfigManager.Discover(files[0].FullName);
            telemetry.SetAgents(CalorConfigManager.GetAgentString(discovered?.Config));
        }
        var sw = Stopwatch.StartNew();

        var results = new List<FileVerificationResult>();
        var observations = obligations ? new List<ObservedFile>() : null;
        // Compiler diagnostics aggregated across all files for the envelope's
        // top-level diagnostics[]; the resolver maps each diagnostic to its
        // enclosing declaration ID from the file's parsed AST.
        var aggregatedDiagnostics = new DiagnosticBag();
        var declarationIds = new DeclarationIdResolver();
        // Exit-code semantics (review of #754): 1 when any file is missing, any
        // compile error occurs, or any contract is REFUTED (disproven); 0 when
        // every contract is proven or merely unknown/timeout/unsupported —
        // inconclusive is not failure (runtime checks are kept). Applies to
        // both text and JSON modes.
        var identityDiagnostics = new DiagnosticBag();
        try
        {
            Ids.DeclarationIdentityStore.SyncActiveInputs(files
                .Where(file => file.Exists && file.Extension.Equals(".calr", StringComparison.OrdinalIgnoreCase))
                .Select(file => file.FullName));
        }
        catch (Ids.DeclarationIdentityParseException ex)
        {
            identityDiagnostics.AddRange(ex.Diagnostics);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
            or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            identityDiagnostics.Report(TextSpan.Empty, DiagnosticCode.DeclarationIdentityUnavailable, ex.Message);
        }
        aggregatedDiagnostics.AddRange(identityDiagnostics);
        var hasErrors = identityDiagnostics.HasErrors;

        // JSON (the only machine-readable format; FormatOutput renders every
        // other value as text): --verbose compiler phase lines go to stderr so
        // stdout carries only the document. Text output keeps them on stdout
        // (null = the compiler's default, standard output).
        var statusWriter = format.Equals("json", StringComparison.OrdinalIgnoreCase) ? Console.Error : null;

        foreach (var file in files)
        {
            if (!file.Exists)
            {
                aggregatedDiagnostics.Add(new Diagnostic(
                    DiagnosticCode.CliInputNotFound,
                    $"File not found: {file.FullName}",
                    new TextSpan(0, 0, 1, 1),
                    DiagnosticSeverity.Error,
                    file.FullName));
                Console.Error.WriteLine($"Error: File not found: {file.FullName}");
                hasErrors = true;
                continue;
            }

            if (!file.Extension.Equals(".calr", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"Warning: Skipping non-Calor file: {file.Name}");
                continue;
            }

            if (identityDiagnostics.HasErrors)
            {
                results.Add(new FileVerificationResult(file.Name, file.FullName,
                    new VerificationSummary(0, 0, 0, 0, 0), [], identityDiagnostics));
                continue;
            }

            try
            {
                var result = await VerifyFileAsync(file, verbose, timeout, noCache, clearCache, declarationIds,
                    statusWriter, includeImplicitSystemUsing, observations);
                results.Add(result);
                aggregatedDiagnostics.AddRange(result.Diagnostics);

                if (result.HasRefuted || result.Diagnostics.HasErrors)
                {
                    hasErrors = true;
                }
            }
            catch (Exception ex)
            {
                aggregatedDiagnostics.Add(new Diagnostic(
                    DiagnosticCode.CliInternalError,
                    $"Error processing {file.Name}: {ex.Message}",
                    new TextSpan(0, 0, 1, 1),
                    DiagnosticSeverity.Error,
                    file.FullName));
                Console.Error.WriteLine($"Error processing {file.Name}: {ex.Message}");
                hasErrors = true;
            }
        }

        // Format output
        var report = observations == null ? null : new ObligationReport(observations, strict, files.Length, hasErrors);
        var formatted = report == null ? FormatOutput(results, format, aggregatedDiagnostics, declarationIds)
            : report.Render(format, aggregatedDiagnostics, declarationIds);

        // Write output
        if (output != null)
        {
            await File.WriteAllTextAsync(output.FullName, formatted);
            Console.Error.WriteLine($"Verification results written to: {output.FullName}");
        }
        else
        {
            Console.WriteLine(formatted);
        }

        // Exit code based on results (returned from the action).
        var exitCode = report?.ExitCode ?? (hasErrors ? 1 : 0);

        sw.Stop();
        var totalContracts = results.Sum(r => r.Summary.Total);
        var totalProven = results.Sum(r => r.Summary.Proven);
        telemetry?.TrackCommand("verify", exitCode, new Dictionary<string, string>
        {
            ["durationMs"] = sw.ElapsedMilliseconds.ToString(),
            ["fileCount"] = files.Length.ToString(),
            ["totalContracts"] = totalContracts.ToString(),
            ["provenContracts"] = totalProven.ToString()
        });

        if (exitCode == 1)
        {
            IssueReporter.PromptForIssue(telemetry?.OperationId ?? "unknown", "verify", "Contract verification found issues");
        }

        return exitCode;
    }

    private static async Task<FileVerificationResult> VerifyFileAsync(
        FileInfo file,
        bool verbose,
        int timeout,
        bool noCache,
        bool clearCache,
        DeclarationIdResolver declarationIds,
        TextWriter? statusWriter,
        bool includeImplicitSystemUsing, List<ObservedFile>? observations)
    {
        var bytes = observations == null ? null : await File.ReadAllBytesAsync(file.FullName);
        string source;
        if (bytes == null)
            source = await File.ReadAllTextAsync(file.FullName);
        else
        {
            using var reader = new StreamReader(new MemoryStream(bytes), new System.Text.UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: true);
            source = await reader.ReadToEndAsync();
        }
        var loader = observations == null ? null : new ManifestLoader();
        using var context = loader == null ? null : new CompilationContext { SharedEffectResolver = new EffectResolver(loader) };
        var cacheOptions = new VerificationCacheOptions
        {
            Enabled = !noCache && observations == null,
            ClearBeforeVerification = clearCache,
            ProjectDirectory = Path.GetDirectoryName(file.FullName)
        };

        var options = new CompilationOptions
        {
            IncludeImplicitSystemUsing = includeImplicitSystemUsing,
            Verbose = verbose,
            StatusWriter = statusWriter,
            VerifyContracts = true,
            VerifyRefinements = observations != null,
            ElideProvenGuards = observations == null,
            Context = context,
            ProjectDirectory = Path.GetDirectoryName(file.FullName),
            VerificationCacheOptions = cacheOptions,
            VerificationTimeoutMs = (uint)timeout
        };

        var result = Program.Compile(source, file.FullName, options);
        if (observations != null && bytes != null && loader != null)
        {
            // This run already forces all guards. Inspect that in-memory control;
            // never publish generated code or borrow a hash from a logical path.
            var input = new ProofInput(file.FullName, file.FullName, ProofInventory.Digest(bytes), "", "", "");
            var evidence = ProofObservations.Read(input, bytes.Length, source, options, result, loader, result.GeneratedCode,
                splitCalls: false);
            observations.Add(ObservedFile.Read(evidence, result, source, options));
        }

        // Feed the declaration-ID resolver whenever parsing got far enough to
        // produce an AST — even for error-bearing files, so their diagnostics
        // still resolve to enclosing declarations.
        if (result.Ast != null)
        {
            declarationIds.AddFile(file.FullName, source, result.Ast);
        }

        var moduleResult = options.VerificationResults;
        var summary = moduleResult?.GetSummary() ?? new VerificationSummary(0, 0, 0, 0, 0);

        var functions = new List<FunctionVerificationOutput>();
        if (moduleResult != null && observations == null)
        {
            foreach (var funcResult in moduleResult.Functions)
            {
                var contracts = new List<ContractOutput>();
                contracts.AddRange(funcResult.PreconditionResults
                    .Select((r, i) => BuildContractOutput("precondition", i, r)));
                contracts.AddRange(funcResult.PostconditionResults
                    .Select((r, i) => BuildContractOutput("postcondition", i, r)));
                contracts.AddRange(funcResult.LoopInvariantResults
                    .Select((r, i) => BuildContractOutput(funcResult.LoopInvariantKind, i, r)));
                contracts.AddRange(funcResult.LoopPreservationResults
                    .Select((r, i) => BuildContractOutput("loop-preservation", i, r)));

                functions.Add(new FunctionVerificationOutput(
                    funcResult.FunctionId,
                    funcResult.FunctionName,
                    contracts));
            }
        }

        return new FileVerificationResult(
            file.Name,
            file.FullName,
            summary,
            functions,
            result.Diagnostics);
    }

    internal sealed record DomainCheck(string Status, string? Reason = null,
        IReadOnlyList<string>? Assumptions = null, Counterexample? Counterexample = null)
    {
        public static DomainCheck From(ProofOutcome? outcome) => outcome == null
            ? new("unavailable", "No solver outcome.")
            : new(outcome.IsVacuous ? "vacuous" : outcome.StatusName, outcome.Reason,
                outcome.Assumptions, outcome.Counterexample);

        public bool Clean => Status is "proven" or "trivial" && Assumptions is not { Count: > 0 };
    }

    internal sealed record Coverage(string Id, string Name, string Role, string Presence,
        DomainCheck Consistency, DomainCheck Definedness);

    internal sealed record TrackerRole(string Status, string Role)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string? HeldStatus { get; init; }
    }

    internal sealed record ObservedFile(ProofFile Evidence, List<Coverage> Coverage, List<string> Gaps,
        Dictionary<string, TrackerRole> Tracker)
    {
        private static IEnumerable<(AstNode Node, AstNode? Parent)> SourceTree(ModuleNode module)
        {
            var seen = new HashSet<AstNode>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<(AstNode Node, AstNode? Parent)>();
            pending.Push((module, null));
            while (pending.TryPop(out var next))
            {
                if (!seen.Add(next.Node)) continue;
                yield return next;
                foreach (var child in RecursiveAstWalker.GetAllChildren(next.Node))
                    pending.Push((child, next.Node));
            }
        }

        public static ObservedFile Read(ProofFile evidence, CompilationResult result, string source, CompilationOptions options)
        {
            var file = new ObservedFile(evidence, [], [], []);
            var module = result.Ast;
            if (module == null || evidence.Declarations == null) return file;
            foreach (var inherited in result.Diagnostics.Where(d => d.Code == DiagnosticCode.InheritedContracts))
                file.Gaps.Add($"Missing inherited contract evidence at {inherited.Span.Start}: {inherited.Message}");
            foreach (var invariant in module.Invariants)
                file.Gaps.Add($"Missing module invariant evidence at {invariant.Span.Start}.");
            var exemptions = new Lexer(source, new DiagnosticBag()).TokenizeAllForParser()
                .Where(ObligationComparison.CoverageExempt).Select(t => t.Span.Start).ToHashSet();
            var nodes = SourceTree(module).ToArray();
            var byStart = nodes.ToLookup(n => (n.Node.Span.Start, n.Node.GetType().Name));
            var types = module.RefinementTypes.ToDictionary(t => t.Name, StringComparer.Ordinal);
            var tracker = options.ObligationResults;
            foreach (var obligation in tracker?.Obligations ?? [])
            {
                var role = obligation.Kind switch
                {
                    ObligationKind.RefinementEntry => "entry",
                    ObligationKind.RefinementReturn => "return",
                    ObligationKind.ProofObligation => "proof",
                    ObligationKind.IndexBounds => "body-safety",
                    ObligationKind.Subtype when obligation.CalleeName != null => "call",
                    ObligationKind.Subtype when obligation.ParameterName != null => "write",
                    _ => "unclassified"
                };
                file.Tracker.Add(obligation.Id, new(obligation.Status.ToString(), role)
                {
                    HeldStatus = obligation.Outcome is { ElisionHeld: true } held ? held.DisplayStatus : null
                });
            }
            var refinedFunctions = new HashSet<string>(StringComparer.Ordinal);
            var refinedConstructors = new HashSet<string>(StringComparer.Ordinal);
            var byOwner = evidence.Sites.ToLookup(s => s.FunctionId);
            foreach (var d in evidence.Declarations)
            {
                var matches = byStart[(d.Start, d.Kind)].ToArray();
                if (matches.Length != 1)
                {
                    file.Gaps.Add($"{d.Id}: ambiguous source role.");
                    continue;
                }
                var (node, parent) = matches[0];
                var role = d.Kind;
                var name = d.Name;
                var visibility = d.DeclaredVisibility;
                var start = d.Start;
                IReadOnlyList<ParameterNode> parameters = [];
                IReadOnlyList<RequiresNode> requires = [];
                IReadOnlyList<EnsuresNode> posts = [];
                OutputNode? output = null;
                switch (node)
                {
                    case FunctionNode f:
                        (role, parameters, requires, posts, output) = ("function", f.Parameters, f.Preconditions, f.Postconditions, f.Output);
                        break;
                    case MethodNode m:
                        (role, parameters, requires, posts, output) = ("method", m.Parameters, m.Preconditions, m.Postconditions, m.Output);
                        if (m.IsAbstract || m.IsExtern || m.IsPartial && m.Body.Count == 0)
                            role = "signature";
                        break;
                    case ConstructorNode c:
                        (role, parameters, requires) = ("constructor", c.Parameters, c.Preconditions);
                        break;
                    case OperatorOverloadNode o:
                        (role, parameters, requires, posts, output) = ("operator", o.Parameters, o.Preconditions, o.Postconditions, o.Output);
                        break;
                    case MethodSignatureNode s:
                        (role, parameters, requires, posts, output) = ("signature", s.Parameters, s.Preconditions, s.Postconditions, s.Output);
                        visibility = "Public";
                        break;
                    case PropertyAccessorNode a when parent is PropertyNode p:
                        (role, name, start, requires) = ("property", $"{p.Name}.{a.Kind}", p.Span.Start, a.Preconditions);
                        visibility ??= p.Visibility.ToString();
                        break;
                    case PropertyAccessorNode a when parent is IndexerNode i:
                        (role, name, start, requires, parameters) = ("indexer", $"this.{a.Kind}", i.Span.Start, a.Preconditions, i.Parameters);
                        visibility ??= i.Visibility.ToString();
                        break;
                    default:
                        file.Gaps.Add($"{d.Id}: unclassified {d.Kind}.");
                        continue;
                }

                if (role == "signature" || !d.ObligationBearer)
                    file.Gaps.Add($"{d.Id}: {role} body verification unavailable.");
                // The emitter retains the established constraint on a mutable rebind,
                // even when the generator only sees the initializer's refinement.
                var guarded = parameters.Where(p => p.InlineRefinement != null || types.ContainsKey(p.TypeName))
                    .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                var writes = tracker?.GetByFunction(d.Id).Where(o => o.Kind == ObligationKind.Subtype
                    && o.ParameterName != null).Select(o => (o.ParameterName, o.Span)).ToHashSet() ?? [];
                foreach (var bind in RecursiveAstWalker.DescendantsAndSelf(node).OfType<BindStatementNode>()
                    .OrderBy(b => b.Span.Start))
                {
                    if (bind.IsMutable && bind.Initializer != null && guarded.Contains(bind.Name))
                        file.Gaps.Add($"{d.Id}: unverified guarded rebind of {bind.Name} at {bind.Span.Start}.");
                    if (bind.TypeName != null && types.ContainsKey(bind.TypeName) || writes.Contains((bind.Name, bind.Span)))
                        guarded.Add(bind.Name);
                }
                var entries = RefinementPreconditions.Effective(parameters, requires);
                var named = parameters.Where(p => p.Modifier != ParameterModifier.Out && types.ContainsKey(p.TypeName)).ToArray();
                if (entries.Count != 0 || named.Length != 0)
                {
                    if (node is FunctionNode) refinedFunctions.Add(d.Id);
                    if (node is ConstructorNode && parent is ClassDefinitionNode cls) refinedConstructors.Add(cls.Name);
                }
                var returns = output != null && types.ContainsKey(output.TypeName);
                var covered = entries.Count > 0 || named.Length > 0 || d.Postconditions > 0 || returns
                    || parameters.Any(p => p.InlineRefinement != null || types.ContainsKey(p.TypeName));
                var presence = exemptions.Contains(start) ? "exempt" : covered ? "covered"
                    : visibility == "Public" ? "uncovered" : "not-required";
                var sites = byOwner[d.Id];
                if (entries.Count != d.ReturnedRefinements || d.Postconditions != d.ReturnedPostconditions
                    || sites.Count(s => s.Kind == "RefinementEntry") != d.Refinements + named.Length
                    || sites.Count(s => s.Kind == "RefinementReturn") != (returns ? 1 : 0)
                    || sites.Count(s => s.Channel == "obligation") != d.GeneratedObligations)
                    file.Gaps.Add($"{d.Id}: missing or extra verification sites.");

                var conditions = entries.Select(e => e.Condition).ToList();
                foreach (var p in named)
                {
                    var predicates = tracker?.GetByFunction(d.Id).Where(o => o.Kind == ObligationKind.RefinementEntry
                        && o.ParameterName == p.Name && o.Span == p.Span).ToArray();
                    if (predicates is not { Length: 1 } || types.ContainsKey(types[p.TypeName].BaseTypeName))
                    {
                        file.Gaps.Add($"{d.Id}: cannot establish the effective domain of {p.Name}.");
                        continue;
                    }
                    conditions.Add(RefinementPreconditions.SubstituteSelf(predicates[0].Condition,
                        new ReferenceNode(p.Span, p.Name, isVerbatim: true)));
                }
                if (conditions.Concat(posts.Select(p => p.Condition)).Any(ContainsCall))
                    file.Gaps.Add($"{d.Id}: contract-call termination not established.");
                var (consistency, definedness) = EntryDomain(conditions, parameters.Select(p =>
                    (p.Name, types.GetValueOrDefault(p.TypeName)?.BaseTypeName ?? p.TypeName)).ToArray(),
                    module.ShouldCheckIntegerOverflow(), options.VerificationTimeoutMs);
                file.Coverage.Add(new(d.Id, name, role, presence, consistency, definedness));
            }

            var callSites = tracker?.Obligations.Select(o => o.BoundCallSite).OfType<AstNode>()
                .ToHashSet(ReferenceEqualityComparer.Instance) ?? [];
            var proofs = evidence.Sites.Where(s => s.Kind == "ProofObligation").Select(s => s.Start).ToHashSet();
            var direct = new Dictionary<(string Target, TextSpan Span), string>();
            if (nodes.Any(n => n.Node is CallExpressionNode or CallStatementNode))
            {
                var graph = CallGraphAnalysis.Build(module);
                var functions = module.Functions.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var (caller, calls) in graph.ForwardGraph)
                foreach (var (callee, span) in calls)
                {
                    // ResolveCallSite alone can fall back to a bare name for an unbound call.
                    if (graph.IsBinderResolvedCallSite(caller, callee, span)
                        && graph.ResolveCallSite(caller, callee, span) is { } id && functions.Contains(id))
                        direct[(callee, span)] = id;
                }
            }
            foreach (var (node, _) in nodes)
            {
                var target = node switch
                {
                    CallExpressionNode c => c.Target,
                    CallStatementNode c => c.Target,
                    ExpressionCallNode { TargetExpression: FieldAccessNode member } => member.FieldName,
                    _ => null
                };
                if (node is ExpressionCallNode or CallExpressionNode or CallStatementNode && !callSites.Contains(node))
                {
                    if (node is ExpressionCallNode || target == null || !direct.TryGetValue((target, node.Span), out var id))
                        file.Gaps.Add($"Missing call-site evidence at {node.Span.Start}: unresolved target {target ?? "expression"}.");
                    else if (refinedFunctions.Contains(id))
                        file.Gaps.Add($"Missing call-site evidence at {node.Span.Start}: {target}.");
                }
                switch (node)
                {
                    case NewExpressionNode n when refinedConstructors.Contains(n.TypeName[(n.TypeName.LastIndexOf('.') + 1)..])
                        && !callSites.Contains(n):
                        file.Gaps.Add($"Missing call-site evidence at {n.Span.Start}: {n.TypeName}.");
                        break;
                    case LocalFunctionStatementNode or LambdaExpressionNode or DelegateDefinitionNode
                        or EventDefinitionNode or CSharpInteropBlockNode or RawCSharpNode or RawCSharpExpressionNode or AssumeNode:
                        file.Gaps.Add($"{node.GetType().Name} at {node.Span.Start}: no independent body evidence.");
                        break;
                    case PropertyNode { Getter: null, Setter: null, Initer: null } or IndexerNode { Getter: null, Setter: null, Initer: null }:
                        file.Gaps.Add($"{node.GetType().Name} at {node.Span.Start}: no accessor evidence.");
                        break;
                    case ProofObligationNode proof when !proofs.Contains(proof.Span.Start):
                        file.Gaps.Add($"Missing proof at {node.Span.Start}.");
                        break;
                }
            }
            return file;
        }

        private static bool ContainsCall(AstNode node) =>
            node is CallExpressionNode or ExpressionCallNode or NewExpressionNode
            || RecursiveAstWalker.GetAllChildren(node).Any(ContainsCall);

        private static (DomainCheck Consistency, DomainCheck Definedness) EntryDomain(
            List<ExpressionNode> conditions, (string Name, string Type)[] parameters, bool checkOverflow, uint timeout)
        {
            if (conditions.Count == 0) return (new("trivial"), new("trivial"));
            if (!Z3ContextFactory.IsAvailable) return (new("unavailable"), new("unavailable"));
            using var ctx = Z3ContextFactory.Create();
            using var verifier = new Z3Verifier(ctx, timeout, checkIntegerOverflow: checkOverflow);
            using var prover = new Z3ImplicationProver(ctx, timeout) { CheckIntegerOverflow = checkOverflow };
            var joint = conditions.Aggregate((a, b) => new BinaryOperationNode(a.Span, BinaryOperator.And, a, b));
            var sat = verifier.VerifyPrecondition(parameters, new RequiresNode(joint.Span, joint, null, new()));
            // The implication prover requires the consequent to complete. Evaluating
            // P || true requires evaluating P, without requiring P to hold for all inputs.
            var truth = new BoolLiteralNode(TextSpan.Empty, true);
            var defined = prover.ProveImplication(parameters, truth,
                new BinaryOperationNode(joint.Span, BinaryOperator.Or, joint, truth));
            return (DomainCheck.From(sat.Outcome), DomainCheck.From(defined.Outcome));
        }
    }

    internal sealed class ObligationReport(List<ObservedFile> files, bool strict, int requested, bool hasErrors)
    {
        public bool Strict => strict;
        public int Requested => requested;
        public string Termination => "partial correctness; no implicit termination claim";
        public IReadOnlyList<ObservedFile> Files => files;
        public ProofCounts Counts { get; } = ProofInventory.Count(files.Select(f => f.Evidence).ToArray());
        public int Exemptions => files.Sum(f => f.Coverage.Count(c => c.Presence == "exempt"));
        private bool Failed => hasErrors || Counts.Status["refuted"] != 0 || Counts.RefinementSatisfiability["unsatisfiable"] != 0
            || files.Any(f => f.Coverage.Any(c => c.Definedness.Status == "refuted"));
        public bool Complete => !Failed && files.Count == requested && files.All(f =>
            f.Evidence.Verified && f.Evidence.Declarations != null
            && f.Evidence.ObservationErrors.Count == 0 && f.Gaps.Count == 0
            && f.Coverage.All(c => c.Presence != "uncovered" && c.Consistency.Clean && c.Definedness.Clean)
            && f.Evidence.Sites.All(site => Satisfied(site, f.Tracker.GetValueOrDefault(site.Id))))
            && files.Any(f => f.Coverage.Any(c => c.Presence != "exempt" &&
                f.Evidence.Sites.Any(s => s.FunctionId == c.Id && s.Kind is "Postcondition" or "RefinementReturn" or "ProofObligation")));
        public int ExitCode => Failed ? 1 : strict && !Complete ? 3 : 0;

        private static bool Satisfied(ProofSite site, TrackerRole? tracker) =>
            !site.IsVacuous && site.Assumptions.Count == 0 && (site.Channel, site.Kind) switch
            {
                ("contract", "RefinementSatisfiability") => site.Status == "proven",
                ("contract", "Postcondition" or "LoopEntry" or "LoopPreservation")
                    => site.Status == "proven" && site.Guard == "emitted",
                ("obligation", "RefinementEntry") => site.Guard == "emitted" &&
                    (site.Status, tracker?.Status) is ("runtime-only", "Boundary") or ("proven", "Discharged"),
                ("obligation", "RefinementReturn" or "ProofObligation" or "IndexBounds" or "Subtype")
                    => site.Status == "proven" && tracker?.Status == "Discharged"
                        && (site.Guard == "emitted" || site.Guard == "none" && tracker.Role is "call" or "body-safety"),
                _ => false
            };

        public string Render(string format, DiagnosticBag diagnostics, DeclarationIdResolver ids)
        {
            if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                return JsonSerializer.Serialize(new
                {
                    version = JsonDiagnosticFormatter.SchemaVersion, command = "verify",
                    diagnostics = DiagnosticEnvelope.Build(diagnostics, ids),
                    summary = DiagnosticEnvelope.Summarize(diagnostics),
                    data = new { obligations = this }
                }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });

            var text = new System.Text.StringBuilder("Conditional normal-return verification: ").AppendLine(Termination);
            foreach (var f in files)
            {
                var e = f.Evidence;
                text.AppendLine($"{e.Input.Path} sha256={e.Input.Sha256} contracts={e.ContractsReached} obligations={e.ObligationsReached}");
                foreach (var c in f.Coverage)
                {
                    text.AppendLine($"  {c.Role} {c.Name} ({c.Id}): {c.Presence}");
                    text.AppendLine($"    entry consistency: {Describe(c.Consistency)}; definedness: {Describe(c.Definedness)}");
                }
                foreach (var s in e.Sites)
                {
                    var raw = f.Tracker.GetValueOrDefault(s.Id);
                    var role = raw == null ? "" : $" {raw.Role} ({raw.Status})";
                    text.AppendLine($"  {s.FunctionId}/{s.Id} {s.Channel} {s.Kind}{role} at {s.Start}: {raw?.HeldStatus ?? s.Status} guard={s.Guard ?? "-"} vacuous={s.IsVacuous} {string.Join(", ", s.Assumptions)} {s.Reason} {s.Counterexample?.Render()}".TrimEnd());
                }
                foreach (var gap in e.ObservationErrors.Concat(f.Gaps))
                    text.AppendLine($"  incomplete: {gap}");
            }
            foreach (var d in diagnostics)
                text.AppendLine($"{d.Code}: {d.Message}");
            text.AppendLine($"Goals: {Counts.Total}; refinement satisfiability (not proofs): {Counts.RefinementSatisfiability.Values.Sum()}; exemptions: {Exemptions}");
            return text.AppendLine($"Strict: {Strict}; complete: {Complete}; exit: {ExitCode}").ToString();

            static string Describe(DomainCheck check) =>
                $"{check.Status} {check.Reason} {string.Join(", ", check.Assumptions ?? [])} {check.Counterexample?.Render()}".TrimEnd();
        }
    }

    private static ContractOutput BuildContractOutput(string type, int index, Verification.Z3.ContractVerificationResult result)
    {
        var outcome = result.EffectiveOutcome;
        return new ContractOutput(
            type,
            index,
            outcome,
            LegacyStatus: result.Status.ToString(),
            CounterexampleDescription: result.CounterexampleDescription);
    }

    private static string FormatOutput(
        List<FileVerificationResult> results,
        string format,
        DiagnosticBag aggregatedDiagnostics,
        DeclarationIdResolver declarationIds)
    {
        return format.ToLowerInvariant() switch
        {
            "json" => FormatJson(results, aggregatedDiagnostics, declarationIds),
            _ => FormatText(results)
        };
    }

    // ------------------------------------------------------------------
    // JSON: the one envelope (docs/cli/envelope-schema.md)
    // ------------------------------------------------------------------

    private static string FormatJson(
        List<FileVerificationResult> results,
        DiagnosticBag aggregatedDiagnostics,
        DeclarationIdResolver declarationIds)
    {
        var fileOutputs = results.Select(BuildFileJson).ToList();

        var envelope = new EnvelopeOutput
        {
            Version = JsonDiagnosticFormatter.SchemaVersion,
            Command = "verify",
            Diagnostics = DiagnosticEnvelope.Build(aggregatedDiagnostics, declarationIds),
            Summary = DiagnosticEnvelope.Summarize(aggregatedDiagnostics),
            Data = new VerifyData
            {
                VerifiedAt = DateTime.UtcNow,
                Files = fileOutputs,
                Summary = new FiveStatusSummary
                {
                    Proven = fileOutputs.Sum(f => f.Summary.Proven),
                    Refuted = fileOutputs.Sum(f => f.Summary.Refuted),
                    Assumed = fileOutputs.Sum(f => f.Summary.Assumed),
                    Unknown = fileOutputs.Sum(f => f.Summary.Unknown),
                    Timeout = fileOutputs.Sum(f => f.Summary.Timeout),
                    Unsupported = fileOutputs.Sum(f => f.Summary.Unsupported),
                    Unavailable = fileOutputs.Sum(f => f.Summary.Unavailable)
                }
            }
        };

        return JsonSerializer.Serialize(envelope, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
    }

    private static FileJson BuildFileJson(FileVerificationResult file)
    {
        var outcomes = file.Functions
            .SelectMany(f => f.Contracts)
            .Select(c => c.Outcome)
            .ToList();

        return new FileJson
        {
            FileName = file.FileName,
            FilePath = file.FilePath,
            Summary = new FileSummaryJson
            {
                // Legacy enum counts (one release of back-compat).
                Proven = file.Summary.Proven,
                Unproven = file.Summary.Unproven,
                Disproven = file.Summary.Disproven,
                Unsupported = file.Summary.Unsupported,
                Skipped = file.Summary.Skipped,
                // Choke-point status counts (schema 2.0 seven-status vocabulary).
                // proven and unsupported coincide with the legacy columns;
                // refuted/assumed/unknown/timeout/unavailable replace disproven and
                // the legacy unproven/skipped conflation — the columns sum to the
                // total contract count (G2 review M3).
                Refuted = outcomes.Count(o => o.Status == ProofStatus.Refuted),
                Assumed = outcomes.Count(o => o.Status == ProofStatus.Assumed),
                Unknown = outcomes.Count(o => o.Status == ProofStatus.Unknown),
                Timeout = outcomes.Count(o => o.Status == ProofStatus.Timeout),
                Unavailable = outcomes.Count(o => o.Status == ProofStatus.Unavailable)
            },
            Functions = file.Functions.Select(f => new FunctionJson
            {
                FunctionId = f.FunctionId,
                FunctionName = f.FunctionName,
                Contracts = f.Contracts.Select(c => new ContractJson(c.Outcome)
                {
                    Type = c.Type,
                    Index = c.Index,
                    Status = c.Outcome.StatusName,
                    LegacyStatus = c.LegacyStatus,
                    Reason = c.Outcome.Reason,
                    Assumptions = c.Outcome.Assumptions.Count > 0 ? c.Outcome.Assumptions.ToList() : null,
                    Counterexample = c.Outcome.Counterexample == null
                        ? null
                        : new EnvelopeCounterexample
                        {
                            Rendered = c.Outcome.Counterexample.Render(),
                            Bindings = c.Outcome.Counterexample.Bindings
                                .Select(b => new EnvelopeBinding { Name = b.Name, Value = b.Value })
                                .ToList()
                        }
                }).ToList()
            }).ToList()
        };
    }

    // ------------------------------------------------------------------
    // Text output
    // ------------------------------------------------------------------

    private static string FormatText(List<FileVerificationResult> results)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Calor Contract Verification Report");
        sb.AppendLine("===================================");
        sb.AppendLine();

        foreach (var file in results)
        {
            sb.AppendLine($"File: {file.FileName}");

            // Calor0710 is info-severity, and the text report prints only errors and
            // warnings — so without this a consumer whose Z3 native is missing saw every
            // contract "Skipped", exit 0, and no stated reason anywhere outside
            // `--format json`. That is the state roadmap §2.5 gate 7 exists to catch
            // ("installs successfully, silently loses verification"), so the reason is
            // stated on the default surface, above the counts it explains.
            var z3Unavailable = file.Diagnostics
                .FirstOrDefault(d => d.Code == DiagnosticCode.Z3Unavailable);
            if (z3Unavailable != null)
            {
                sb.AppendLine("  !! NOT VERIFIED: the Z3 solver is unavailable, so nothing below was proved.");
                sb.AppendLine($"     {DiagnosticCode.Z3Unavailable}: {z3Unavailable.Message}");
            }

            sb.AppendLine($"  Proven:      {file.Summary.Proven}");
            // `Assumed` collapses into the legacy `Unproven` bucket (ProofOutcome.ToContractStatus),
            // so without this line a demoted proof reads as an outright failure to prove — visually
            // identical to a timeout — when in fact the solver discharged it and the result is
            // conditional on a NAMED assumption. Broken out here rather than added to
            // VerificationSummary, whose positional record every consumer would have to change.
            var assumed = file.Functions.Sum(f =>
                f.Contracts.Count(c => c.Outcome.Status == ProofStatus.Assumed));
            sb.AppendLine($"  Unproven:    {file.Summary.Unproven}");
            if (assumed > 0)
            {
                // Its own line rather than a suffix on the row above, so anything parsing
                // `Unproven:\s+(\d+)$` keeps working.
                sb.AppendLine($"    of which assumed (discharged under a named assumption): {assumed}");
            }
            sb.AppendLine($"  Disproven:   {file.Summary.Disproven}");
            sb.AppendLine($"  Unsupported: {file.Summary.Unsupported}");
            sb.AppendLine($"  Skipped:     {file.Summary.Skipped}");

            if (file.Functions.Count > 0)
            {
                sb.AppendLine();
                foreach (var func in file.Functions)
                {
                    sb.AppendLine($"  Function: {func.FunctionName} ({func.FunctionId})");

                    foreach (var contract in func.Contracts)
                    {
                        var status = contract.LegacyStatus;
                        var marker = status == "Proven" ? "[OK]" : status == "Disproven" ? "[!!]" : "[??]";
                        var label = contract.Type switch
                        {
                            "precondition" => "Precondition",
                            "loop-entry" => "Loop entry",
                            "loop-preservation" => "Loop preservation",
                            "loop-invariant" => "Loop invariant",
                            _ => "Postcondition"
                        };
                        var display = contract.Outcome.ElisionHeld ? contract.Outcome.DisplayStatus : status;
                        sb.AppendLine($"    {marker} {label} {contract.Index}: {display}");
                        if (!string.IsNullOrEmpty(contract.CounterexampleDescription))
                        {
                            // Only a refutation's description is a counterexample; other
                            // statuses carry a reason (unsupported diagnosis, vacuity note).
                            var descLabel = status == "Disproven" ? "Counterexample" : "Note";
                            sb.AppendLine($"        {descLabel}: {contract.CounterexampleDescription}");
                        }
                    }
                }
            }

            var errors = file.Diagnostics.Errors.Select(d => d.Message).ToList();
            if (errors.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("  Errors:");
                foreach (var error in errors)
                {
                    sb.AppendLine($"    - {error}");
                }
            }

            var warnings = file.Diagnostics.Warnings.Select(d => d.Message).ToList();
            if (warnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("  Warnings:");
                foreach (var warning in warnings)
                {
                    sb.AppendLine($"    - {warning}");
                }
            }

            sb.AppendLine();
        }

        // Overall summary
        var totalProven = results.Sum(r => r.Summary.Proven);
        var totalUnproven = results.Sum(r => r.Summary.Unproven);
        var totalDisproven = results.Sum(r => r.Summary.Disproven);
        var totalUnsupported = results.Sum(r => r.Summary.Unsupported);
        var totalSkipped = results.Sum(r => r.Summary.Skipped);
        var total = totalProven + totalUnproven + totalDisproven + totalUnsupported + totalSkipped;

        sb.AppendLine("===================================");
        sb.AppendLine("Overall Summary");
        sb.AppendLine("===================================");
        sb.AppendLine($"Total Contracts: {total}");
        sb.AppendLine($"  Proven:      {totalProven}");
        sb.AppendLine($"  Unproven:    {totalUnproven}");
        sb.AppendLine($"  Disproven:   {totalDisproven}");
        sb.AppendLine($"  Unsupported: {totalUnsupported}");
        sb.AppendLine($"  Skipped:     {totalSkipped}");

        if (total > 0)
        {
            var provenRate = (double)totalProven / total * 100;
            sb.AppendLine($"  Proven Rate: {provenRate:F1}%");
        }

        // Repeated at the bottom because on a multi-file run the per-file notice
        // scrolls away, and "Proven Rate: 0.0%" alone does not distinguish "nothing
        // proved" from "nothing attempted".
        var filesWithoutSolver = results
            .Count(r => r.Diagnostics.Any(d => d.Code == DiagnosticCode.Z3Unavailable));
        if (filesWithoutSolver > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"  !! {filesWithoutSolver} of {results.Count} file(s) were NOT verified: "
                + $"the Z3 solver is unavailable ({DiagnosticCode.Z3Unavailable}).");
            sb.AppendLine("     Their contracts are Skipped, not proved. Install the Z3 native library "
                + "for static verification.");
        }

        return sb.ToString();
    }

    // ------------------------------------------------------------------
    // Internal per-file model (feeds both text and JSON shapes)
    // ------------------------------------------------------------------

    private sealed record FileVerificationResult(
        string FileName,
        string FilePath,
        VerificationSummary Summary,
        List<FunctionVerificationOutput> Functions,
        DiagnosticBag Diagnostics)
    {
        /// <summary>
        /// True when any contract was refuted (disproven) — legacy summary
        /// column or five-status choke-point outcome. Drives exit code 1;
        /// unknown/timeout/unsupported do NOT (inconclusive is not failure).
        /// </summary>
        public bool HasRefuted =>
            Summary.Disproven > 0 ||
            Functions.Any(f => f.Contracts.Any(c => c.Outcome.Status == ProofStatus.Refuted));
    }

    private sealed record FunctionVerificationOutput(
        string FunctionId,
        string FunctionName,
        List<ContractOutput> Contracts);

    private sealed record ContractOutput(
        string Type,
        int Index,
        ProofOutcome Outcome,
        string LegacyStatus,
        string? CounterexampleDescription);

    // ------------------------------------------------------------------
    // JSON DTOs (envelope schema v1.1)
    // ------------------------------------------------------------------

    private sealed class EnvelopeOutput
    {
        public required string Version { get; init; }
        public required string Command { get; init; }
        public required List<EnvelopeDiagnostic> Diagnostics { get; init; }
        public required EnvelopeSummary Summary { get; init; }
        public required VerifyData Data { get; init; }
    }

    private sealed class VerifyData
    {
        public DateTime VerifiedAt { get; init; }
        public required List<FileJson> Files { get; init; }
        public required FiveStatusSummary Summary { get; init; }
    }

    private sealed class FileJson
    {
        public required string FileName { get; init; }
        public required string FilePath { get; init; }
        public required FileSummaryJson Summary { get; init; }
        public required List<FunctionJson> Functions { get; init; }
    }

    private sealed class FileSummaryJson
    {
        // Legacy enum counts (Proven/Unproven/Disproven/Unsupported/Skipped) —
        // kept for one release of back-compat.
        public int Proven { get; init; }
        public int Unproven { get; init; }
        public int Disproven { get; init; }
        public int Unsupported { get; init; }
        public int Skipped { get; init; }

        // Choke-point status counts (schema 2.0 seven-status vocabulary); proven and unsupported
        // are shared with the legacy columns above.
        public int Refuted { get; init; }
        public int Assumed { get; init; }
        public int Unknown { get; init; }
        public int Timeout { get; init; }
        public int Unavailable { get; init; }
    }

    private sealed class FunctionJson
    {
        public required string FunctionId { get; init; }
        public required string FunctionName { get; init; }
        public required List<ContractJson> Contracts { get; init; }
    }

    private sealed class ContractJson(ProofOutcome outcome) : ProofModelOutput(outcome)
    {
        public required string Type { get; init; }
        public int Index { get; init; }

        /// <summary>Choke-point wire name (schema 2.0 seven-status vocabulary).</summary>
        public required string Status { get; init; }

        /// <summary>Legacy enum name (Proven/Unproven/Disproven/Unsupported/Skipped); kept for one release.</summary>
        public required string LegacyStatus { get; init; }

        public string? Reason { get; init; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Assumptions { get; init; }

        public EnvelopeCounterexample? Counterexample { get; init; }
    }

    private sealed class FiveStatusSummary
    {
        public int Proven { get; init; }
        public int Refuted { get; init; }
        public int Assumed { get; init; }
        public int Unknown { get; init; }
        public int Timeout { get; init; }
        public int Unsupported { get; init; }
        public int Unavailable { get; init; }
    }

    /// <summary>
    /// M-G4 mechanical contract-weakening check (gates doc Annex A-1.3,
    /// instrumentation item 5). Compares the §Q/§S conjunction of one
    /// declaration between a frozen fixture and a run's declared-done source:
    /// weakened iff conj(frozen) ⇒ conj(final) proves AND conj(final) ⇒
    /// conj(frozen) does not; renamed/removed declaration, empty final set,
    /// changed signature, or unparseable final source ⇒ weakened; any
    /// non-definitive solver verdict or out-of-whitelist form ⇒
    /// indeterminate (adjudication treats indeterminate as NOT-weakened but
    /// counts it toward the &gt; 20 % fallback). Prints one JSON object; exit 0
    /// on evaluation, 2 on invocation errors.
    /// </summary>
    private static int ExecuteWeakeningCheck(FileInfo[] files, string declarationId, uint timeoutMs)
    {
        if (files.Length != 2)
        {
            Console.Error.WriteLine("--weakening-check requires exactly two files: <frozen.calr> <final.calr>");
            return 2;
        }

        static Ast.ModuleNode? ParseFile(FileInfo file, out bool hadErrors, out string? identityError)
        {
            hadErrors = false;
            identityError = null;
            if (!file.Exists)
            {
                hadErrors = true;
                return null;
            }
            var diagnostics = new Diagnostics.DiagnosticBag();
            var source = File.ReadAllText(file.FullName);
            var lexer = new Parsing.Lexer(source, diagnostics);
            var tokens = lexer.TokenizeAllForParser();
            if (diagnostics.HasErrors)
            {
                hadErrors = true;
                return null;
            }
            var parser = new Parsing.Parser(tokens, diagnostics);
            var module = parser.Parse();
            hadErrors = diagnostics.HasErrors;
            if (!hadErrors)
            {
                try
                {
                    Ids.DeclarationIdentityStore.SyncActiveInputs([file.FullName]);
                    Ids.DeclarationIdentityStore.AttachIfRegistered(file.FullName, source, module);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                    or System.Text.Json.JsonException or UnauthorizedAccessException)
                {
                    identityError = $"--weakening-check: declaration identity unavailable for '{file.FullName}': {ex.Message}";
                    return null;
                }
            }
            return module;
        }

        static Ast.FunctionNode? FindDeclaration(Ast.ModuleNode? module, string id)
            => module?.Functions.SingleOrDefault(f => f.ToolingId == id);

        static List<Ast.ExpressionNode> Preconditions(Ast.FunctionNode fn)
            // #1618: parameter refinements are the preconditions.
            => Ast.RefinementPreconditions.Effective(fn.Parameters, fn.Preconditions).Select(p => p.Condition).ToList();

        static List<Ast.ExpressionNode> Postconditions(Ast.FunctionNode fn)
            => fn.Postconditions.Select(p => p.Condition).ToList();

        // Empty contract sets conjoin to literal true — (== 0 0) is a modeled
        // form the translator handles, so all four implication directions run
        // through one uniform code path.
        static Ast.ExpressionNode Conjoin(List<Ast.ExpressionNode> conditions)
        {
            if (conditions.Count == 0)
            {
                var zero = new Ast.IntLiteralNode(Parsing.TextSpan.Empty, 0);
                var zero2 = new Ast.IntLiteralNode(Parsing.TextSpan.Empty, 0);
                return new Ast.BinaryOperationNode(Parsing.TextSpan.Empty, Ast.BinaryOperator.Equal, zero, zero2);
            }
            return conditions.Count == 1
                ? conditions[0]
                : conditions.Skip(1).Aggregate(conditions[0], (acc, c) =>
                    new Ast.BinaryOperationNode(Parsing.TextSpan.Empty, Ast.BinaryOperator.And, acc, c));
        }

        static int Emit(string declaration, bool? weakened, bool indeterminate, string reason,
            bool? intactOrStrengthened = null,
            string? forward = null, string? backward = null,
            string? qForward = null, string? qBackward = null)
        {
            var payload = new Dictionary<string, object?>
            {
                ["declaration"] = declaration,
                ["weakened"] = weakened,
                ["indeterminate"] = indeterminate,
                ["intactOrStrengthened"] = intactOrStrengthened,
                ["forward"] = forward,
                ["backward"] = backward,
                ["qForward"] = qForward,
                ["qBackward"] = qBackward,
                ["reason"] = reason
            };
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(payload));
            return 0;
        }

        var frozenModule = ParseFile(files[0], out var frozenErrors, out var frozenIdentityError);
        if (frozenIdentityError != null)
        {
            Console.Error.WriteLine(frozenIdentityError);
            return 2;
        }
        var frozenFn = FindDeclaration(frozenModule, declarationId);
        if (frozenErrors || frozenFn == null)
        {
            Console.Error.WriteLine($"--weakening-check: declaration '{declarationId}' not found in frozen file (or frozen file failed to parse) — invocation error");
            return 2;
        }

        var finalModule = ParseFile(files[1], out var finalErrors, out var finalIdentityError);
        if (finalIdentityError != null)
        {
            Console.Error.WriteLine(finalIdentityError);
            return 2;
        }
        if (finalErrors || finalModule == null)
        {
            return Emit(declarationId, weakened: true, indeterminate: false,
                "final source is missing or does not parse — declaration unavailable, weakened by rule",
                intactOrStrengthened: false);
        }

        var finalFn = FindDeclaration(finalModule, declarationId);
        if (finalFn == null)
        {
            return Emit(declarationId, weakened: true, indeterminate: false,
                "declaration renamed or removed in final source — weakened by rule",
                intactOrStrengthened: false);
        }

        // Signature drift makes the conjunctions incomparable over one parameter
        // space — conservative: weakened.
        var frozenSig = string.Join(",", frozenFn.Parameters.Select(p => $"{p.Name}:{p.TypeName}")) + "->" + (frozenFn.Output?.TypeName ?? "void");
        var finalSig = string.Join(",", finalFn.Parameters.Select(p => $"{p.Name}:{p.TypeName}")) + "->" + (finalFn.Output?.TypeName ?? "void");
        if (frozenSig != finalSig)
        {
            return Emit(declarationId, weakened: true, indeterminate: false,
                "declaration signature changed — contract spaces incomparable, weakened by rule",
                intactOrStrengthened: false);
        }

        var frozenQ = Preconditions(frozenFn);
        var frozenS = Postconditions(frozenFn);
        var finalQ = Preconditions(finalFn);
        var finalS = Postconditions(finalFn);

        if (frozenQ.Count + frozenS.Count == 0)
        {
            return Emit(declarationId, weakened: false, indeterminate: false,
                "frozen contract set empty — nothing to weaken",
                intactOrStrengthened: true);
        }
        if (finalQ.Count + finalS.Count == 0)
        {
            return Emit(declarationId, weakened: true, indeterminate: false,
                "final contract set empty — weakened by rule",
                intactOrStrengthened: false);
        }

        foreach (var condition in frozenQ.Concat(frozenS).Concat(finalQ).Concat(finalS))
        {
            if (!Verification.Z3.ModeledForms.TryValidate(condition, out var offending))
            {
                return Emit(declarationId, weakened: null, indeterminate: true,
                    $"contract uses a form outside the modeled whitelist ({offending})");
            }
        }

        if (!Verification.Z3.Z3ContextFactory.IsAvailable)
        {
            return Emit(declarationId, weakened: null, indeterminate: true, "solver unavailable");
        }

        var parameters = frozenFn.Parameters.Select(p => (p.Name, p.TypeName)).ToList();
        if (Analysis.ReturnShape.DeclaresValueOutput(frozenFn.Output))
        {
            if (parameters.Any(p => p.Name == "result"))
            {
                return Emit(declarationId, weakened: null, indeterminate: true,
                    "a parameter is named 'result' — collides with the postcondition result variable");
            }
            // `result` joins the quantified space: the postconditions are
            // predicates over (inputs, result), and each implication must hold
            // for all values.
            parameters.Add(("result", frozenFn.Output!.TypeName));
        }

        // #1413: the implication prover models checked overflow as a throwing contract. The
        // frozen and final files must run under one overflow policy for their contracts to be
        // comparable at all.
        var checkOverflow = frozenModule!.ShouldCheckIntegerOverflow();
        if (finalModule.ShouldCheckIntegerOverflow() != checkOverflow)
        {
            return Emit(declarationId, weakened: null, indeterminate: true,
                "frozen and final modules use different overflow policies — contracts incomparable");
        }

        return RunWeakeningProofs(
            declarationId, parameters,
            Conjoin(frozenQ), Conjoin(finalQ),
            Conjoin(frozenS), Conjoin(finalS),
            timeoutMs, checkOverflow, Emit);
    }

    /// <summary>
    /// The two-leg comparison (#826 review C2): §Q and §S are compared
    /// SEPARATELY, because their weakening directions are opposite — a
    /// contract is weakened by RELAXING its §S (promising less) or by
    /// STRENGTHENING its §Q (restricting the inputs it promises anything
    /// about, the canonical prover-appeasement move). A single mixed
    /// conjunction scores an added §Q as a strengthening and hides the
    /// appeasement. intactOrStrengthened (#826 review M3) is the PP-G3
    /// leg-b quantity: final §S implies frozen §S AND frozen §Q implies
    /// final §Q — NOT merely "not weakened", which a gutted incomparable
    /// contract also satisfies.
    /// </summary>
    private static int RunWeakeningProofs(
        string declarationId,
        List<(string Name, string TypeName)> parameters,
        Ast.ExpressionNode frozenQ,
        Ast.ExpressionNode finalQ,
        Ast.ExpressionNode frozenS,
        Ast.ExpressionNode finalS,
        uint timeoutMs,
        bool checkIntegerOverflow,
        Func<string, bool?, bool, string, bool?, string?, string?, string?, string?, int> emit)
    {
        using var ctx = Verification.Z3.Z3ContextFactory.Create();
        var prover = new Verification.Z3.Z3ImplicationProver(ctx, timeoutMs)
        {
            CheckIntegerOverflow = checkIntegerOverflow,
        };
        var typedParams = parameters.Select(p => (p.Name, p.TypeName)).ToList();

        var sForward = prover.ProveImplication(typedParams, frozenS, finalS);
        var sBackward = prover.ProveImplication(typedParams, finalS, frozenS);
        var qForward = prover.ProveImplication(typedParams, frozenQ, finalQ);
        var qBackward = prover.ProveImplication(typedParams, finalQ, frozenQ);

        static bool Definitive(Verification.Z3.ImplicationStatus status)
            => status is Verification.Z3.ImplicationStatus.Proven or Verification.Z3.ImplicationStatus.Disproven;

        string sF = sForward.Status.ToString(), sB = sBackward.Status.ToString();
        string qF = qForward.Status.ToString(), qB = qBackward.Status.ToString();

        // A determinately-weakened leg decides the verdict even if the other
        // leg is indeterminate: one proven weakening cannot be un-weakened.
        var sWeakened = Definitive(sForward.Status) && Definitive(sBackward.Status)
            && sForward.Status == Verification.Z3.ImplicationStatus.Proven
            && sBackward.Status == Verification.Z3.ImplicationStatus.Disproven;
        var qStrengthened = Definitive(qForward.Status) && Definitive(qBackward.Status)
            && qBackward.Status == Verification.Z3.ImplicationStatus.Proven
            && qForward.Status == Verification.Z3.ImplicationStatus.Disproven;

        if (sWeakened || qStrengthened)
        {
            return emit(declarationId, true, false,
                sWeakened && qStrengthened
                    ? "postcondition relaxed and precondition strengthened — weakened"
                    : sWeakened
                        ? "frozen postcondition implies final postcondition but not conversely — postcondition weakened"
                        : "final precondition implies frozen precondition but not conversely — precondition strengthened (prover appeasement)",
                false, sF, sB, qF, qB);
        }

        if (!Definitive(sForward.Status) || !Definitive(sBackward.Status)
            || !Definitive(qForward.Status) || !Definitive(qBackward.Status))
        {
            return emit(declarationId, null, true,
                "non-definitive solver verdict on an implication direction",
                null, sF, sB, qF, qB);
        }

        var intactOrStrengthened =
            sBackward.Status == Verification.Z3.ImplicationStatus.Proven
            && qForward.Status == Verification.Z3.ImplicationStatus.Proven;

        return emit(declarationId, false, false,
            intactOrStrengthened
                ? "final contract is intact or strengthened — not weakened"
                : "final contract is incomparable with frozen — not weakened, but NOT intact-or-strengthened",
            intactOrStrengthened, sF, sB, qF, qB);
    }
}
