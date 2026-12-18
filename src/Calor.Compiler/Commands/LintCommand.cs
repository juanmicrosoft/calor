using System.CommandLine;
using System.Diagnostics;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Formatting;
using Calor.Compiler.Init;
using Calor.Compiler.Parsing;
using Calor.Compiler.Telemetry;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3;

namespace Calor.Compiler.Commands;

/// <summary>
/// CLI command for linting Calor source files.
/// Checks and optionally fixes code for agent-optimal format compliance.
/// </summary>
public static class LintCommand
{
    public static Command Create()
    {
        var inputArgument = new Argument<FileInfo[]>("files")
        {
            Description = "The Calor source file(s) to lint",
            Arity = ArgumentArity.OneOrMore
        };

        var fixOption = new Option<bool>("--fix", "-f")
        {
            Description = "Auto-fix lint issues through the lossless validated formatter"
        };

        var experimentalOption = new Option<bool>("--experimental")
        {
            Description = "Deprecated compatibility flag. Lossless validated fixes are enabled by default."
        };

        var checkOption = new Option<bool>("--check", "-c")
        {
            Description = "Check only, exit 1 if issues found"
        };

        var verboseOption = new Option<bool>("--verbose", "-v")
        {
            Description = "Show detailed lint issues"
        };

        // Unlike the root command, --format has NO -f short alias here: -f is
        // taken by --fix on lint. Documented in docs/cli/structured-output.md.
        var formatOption = new Option<string>("--format")
        {
            Description = "Output format: text (human-readable), json, or sarif (machine-readable diagnostics on stdout). Note: no -f alias on lint (-f means --fix).",
            DefaultValueFactory = _ => "text"
        };
        formatOption.AcceptOnlyFromAmong("text", "json", "sarif");

        var command = new Command("lint", "Check and fix Calor code for agent-optimal format")
        {
            inputArgument,
            fixOption,
            checkOption,
            verboseOption,
            formatOption,
            experimentalOption
        };

        // Return the exit code from the action: Main returns InvokeAsync's
        // result as the process exit code, which would stomp a bare
        // Environment.ExitCode assignment (lint --check must exit nonzero on issues).
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var wantsFix = parseResult.GetValue(fixOption);

            return await ExecuteAsync(
                parseResult.GetValue(inputArgument)!,
                wantsFix,
                parseResult.GetValue(checkOption),
                parseResult.GetValue(verboseOption),
                parseResult.GetValue(formatOption) ?? "text");
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(FileInfo[] files, bool fix, bool check, bool verbose, string format)
    {
        var telemetry = CalorTelemetry.IsInitialized ? CalorTelemetry.Instance : null;
        telemetry?.SetCommand("lint");
        if (telemetry != null && files.Length > 0)
        {
            var discovered = CalorConfigManager.Discover(files[0].FullName);
            telemetry.SetAgents(CalorConfigManager.GetAgentString(discovered?.Config));
        }
        var sw = Stopwatch.StartNew();

        // Structured output (--format json|sarif): all diagnostics (parse errors
        // and lint style issues) are aggregated and serialized through the shared
        // DiagnosticFormatter surface to stdout; human-oriented status messages
        // move to stderr so stdout stays machine-parseable.
        var structuredOutput = !format.Equals("text", StringComparison.OrdinalIgnoreCase);
        var diagnosticSink = structuredOutput ? new DiagnosticBag() : null;
        // Span→declaration-ID resolver (envelope schema v1.1): built from each
        // file's parsed AST so structured diagnostics carry declarationId.
        // Files that fail to parse simply contribute no entries (their
        // diagnostics get a null declarationId).
        var declarationIds = structuredOutput ? new Ids.DeclarationIdResolver() : null;
        var statusOut = structuredOutput ? Console.Error : Console.Out;

        var totalFiles = 0;
        var filesWithIssues = 0;
        var fixedFiles = 0;
        var errorFiles = 0;
        var suppressedFixFiles = 0;
        var totalIssues = 0;

        foreach (var file in files)
        {
            totalFiles++;

            if (!file.Exists)
            {
                diagnosticSink?.Add(new Diagnostic(
                    DiagnosticCode.LintFileNotFound,
                    $"File not found: {file.FullName}",
                    new TextSpan(0, 0, 1, 1),
                    DiagnosticSeverity.Error,
                    file.FullName));
                Console.Error.WriteLine($"Error: File not found: {file.FullName}");
                errorFiles++;
                continue;
            }

            if (!file.Extension.Equals(".calr", StringComparison.OrdinalIgnoreCase))
            {
                // Not lintable — an error in all output modes so `calor lint`
                // never silently exits 0 after skipping its input.
                diagnosticSink?.Add(new Diagnostic(
                    DiagnosticCode.LintUnsupportedFileType,
                    $"Cannot lint non-Calor file: {file.Name}",
                    new TextSpan(0, 0, 1, 1),
                    DiagnosticSeverity.Error,
                    file.FullName));
                Console.Error.WriteLine($"Error: Cannot lint non-Calor file: {file.Name}");
                errorFiles++;
                continue;
            }

            try
            {
                var result = await LintFileAsync(file.FullName, verbose, fix);
                diagnosticSink?.AddRange(result.Diagnostics);
                if (declarationIds != null && result.Ast != null)
                {
                    declarationIds.AddFile(file.FullName, result.OriginalContent, result.Ast);
                }

                if (!result.ParseSuccess)
                {
                    if (!structuredOutput)
                    {
                        Console.Error.WriteLine($"Error parsing {file.Name}:");
                        foreach (var error in result.ParseErrors)
                        {
                            Console.Error.WriteLine($"  {error}");
                        }
                    }
                    errorFiles++;
                    continue;
                }

                if (result.ProcessingError != null)
                {
                    if (!structuredOutput)
                    {
                        Console.Error.WriteLine(
                            $"Error formatting {file.Name}: {result.ProcessingError}");
                    }
                    errorFiles++;
                    continue;
                }

                if (fix && result.FixSuppressedReason != null)
                {
                    Console.Error.WriteLine(
                        $"Warning: fix suppressed for {file.Name}: {result.FixSuppressedReason}");
                    suppressedFixFiles++;
                }

                var hasLintInfo = false;
                if (!structuredOutput)
                {
                    foreach (var info in result.Diagnostics.Where(d => d.Code is DiagnosticCode.LintTrivialPostcondition or DiagnosticCode.Z3Unavailable))
                    {
                        hasLintInfo = true;
                        Console.WriteLine($"{file.Name}:{info.Span.Line}: info {info.Code}: {info.Message}");
                    }
                }

                totalIssues += result.Issues.Count;

                if (result.Issues.Count > 0)
                {
                    filesWithIssues++;

                    if (!structuredOutput && (verbose || (!fix && !check)))
                    {
                        Console.WriteLine($"{file.Name}: {result.Issues.Count} issue(s)");
                        foreach (var issue in result.Issues)
                        {
                            Console.WriteLine($"  Line {issue.Line}: {issue.Message}");
                        }
                    }

                    if (fix)
                    {
                        if (result.FixSuppressedReason == null)
                        {
                            if (result.HasCanonicalEdits)
                                await SafeSourceFile.WriteParsedAsync(
                                    result.Snapshot!, result.FixedContent, persisted =>
                                    {
                                        if (!string.Equals(persisted, result.FixedContent, StringComparison.Ordinal))
                                            throw new InvalidDataException("Persisted source does not match the validated patch.");
                                    });
                            else
                                await SafeSourceFile.WriteFormattedAsync(
                                    result.Snapshot!,
                                    result.FixedContent,
                                    new CalorFormatter());
                            statusOut.WriteLine($"Fixed: {file.Name}");
                            fixedFiles++;
                        }
                    }
                    else if (check && !structuredOutput)
                    {
                        Console.WriteLine($"Would fix: {file.Name} ({result.Issues.Count} issues)");
                    }
                }
                else if (verbose && !structuredOutput && !hasLintInfo)
                {
                    Console.WriteLine($"{file.Name}: OK");
                }
            }
            catch (Exception ex)
            {
                diagnosticSink?.Add(new Diagnostic(
                    DiagnosticCode.LintProcessingError,
                    $"Error processing {file.Name}: {ex.Message}",
                    new TextSpan(0, 0, 1, 1),
                    DiagnosticSeverity.Error,
                    file.FullName));
                Console.Error.WriteLine($"Error processing {file.Name}: {ex.Message}");
                errorFiles++;
            }
        }

        if (diagnosticSink != null)
        {
            var formatter = DiagnosticFormatterFactory.Create(format, declarationIds);
            Console.WriteLine(formatter.Format(diagnosticSink));
        }

        // Summary
        if (!structuredOutput && (verbose || files.Length > 1))
        {
            Console.WriteLine();
            Console.WriteLine($"Linted {totalFiles} file(s), {totalIssues} issue(s) found");
            if (fix)
            {
                Console.WriteLine($"  Fixed: {fixedFiles}");
            }
            if (errorFiles > 0)
            {
                Console.WriteLine($"  Errors: {errorFiles}");
            }
            if (suppressedFixFiles > 0)
            {
                Console.WriteLine($"  Fixes conservatively suppressed: {suppressedFixFiles}");
            }
        }

        // Exit code: 2 = file/processing errors, 1 = lint issues found
        // (without --fix), 0 = clean. Returned (not set via Environment.ExitCode,
        // which Main's InvokeAsync return value would stomp).
        var exitCode = 0;
        if (errorFiles > 0)
        {
            exitCode = 2;
        }
        else if (suppressedFixFiles > 0
            || ((check || !fix) && filesWithIssues > 0))
        {
            exitCode = 1;
        }

        sw.Stop();
        telemetry?.TrackCommand("lint", exitCode, new Dictionary<string, string>
        {
            ["durationMs"] = sw.ElapsedMilliseconds.ToString(),
            ["fileCount"] = totalFiles.ToString(),
            ["issueCount"] = totalIssues.ToString()
        });
        if (exitCode != 0)
        {
            IssueReporter.PromptForIssue(telemetry?.OperationId ?? "unknown", "lint", "Lint check failed");
        }

        return exitCode;
    }

    private static void DiagnoseTrivialPostconditions(
        Ast.ModuleNode module, IEnumerable<Ast.FunctionNode> subjects, DiagnosticBag diagnostics)
    {
        using var context = Z3ContextFactory.Create();
        using var verifier = new Z3Verifier(context, checkIntegerOverflow: module.ShouldCheckIntegerOverflow());
        foreach (var function in subjects)
        {
            var variables = function.Parameters.Select(p => (p.Name, p.TypeName)).ToList();
            if (variables.Any(p => p.Name == "result") ||
                variables.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != variables.Count)
                continue;

            // Model result as another free input, not an output that the verifier must bind
            // to a return expression. Neither entry refinements nor sibling clauses are premises.
            var output = Analysis.ReturnShape.GetAsyncReturnTypes(
                function.Output?.TypeName ?? "void", function.IsAsync, module,
                function.TypeParameters.Select(p => p.Name)).BodyType;
            if (!Analysis.ReturnShape.IsVoidType(output))
                variables.Add(("result", output));

            foreach (var post in function.Postconditions)
            {
                var query = verifier.VerifyPostcondition(variables, outputType: null,
                    preconditions: [], postcondition: post, body: null);
                if (query.Outcome is { Status: ProofStatus.Proven, IsVacuous: false } &&
                    query.Warnings is not { Count: > 0 })
                    diagnostics.ReportInfo(post.Span, DiagnosticCode.LintTrivialPostcondition,
                        $"Postcondition in '{function.Name}' is always true without the body or preconditions; it constrains nothing.");
            }
        }
    }

    private static async Task<LintResult> LintFileAsync(
        string filePath,
        bool verbose,
        bool attemptFix)
    {
        _ = verbose;
        var snapshot = await SourceFileSnapshot.ReadAsync(filePath);
        var source = snapshot.Text;
        var diagnostics = LosslessSourceDocument.DiagnoseTrailingWhitespace(source, filePath);
        var issues = diagnostics.Select(diagnostic =>
            new LintIssue(diagnostic.Span.Line, diagnostic.Code, diagnostic.Message)).ToList();

        var lexer = new Lexer(source, diagnostics);
        var tokens = lexer.TokenizeAllForParser();

        if (diagnostics.HasErrors)
        {
            return new LintResult
            {
                ParseSuccess = false,
                ParseErrors = diagnostics.Errors.Select(e => e.Message).ToList(),
                Issues = issues,
                OriginalContent = source,
                FixedContent = source,
                Diagnostics = diagnostics,
                Snapshot = snapshot
            };
        }

        var parser = new Parser(tokens, diagnostics);
        var ast = parser.Parse();

        if (diagnostics.HasErrors)
        {
            return new LintResult
            {
                ParseSuccess = false,
                ParseErrors = diagnostics.Errors.Select(e => e.Message).ToList(),
                Issues = issues,
                OriginalContent = source,
                FixedContent = source,
                Diagnostics = diagnostics,
                Snapshot = snapshot
            };
        }

        diagnostics.AddRange(LosslessSourceDocument.DiagnoseCanonicalUsage(source, filePath, ast));
        issues = diagnostics.Select(diagnostic =>
            new LintIssue(diagnostic.Span.Line, diagnostic.Code, diagnostic.Message)).ToList();

        // Informational only: never count this as a format issue or attempt a fix.
        var subjects = ContractVerificationPass.EnumerateContractBearers(ast)
            .Where(function => function.Postconditions.Count > 0).ToList();
        if (subjects.Count > 0)
        {
            if (Z3ContextFactory.IsAvailable)
                DiagnoseTrivialPostconditions(ast, subjects, diagnostics);
            else
                diagnostics.ReportInfo(ast.Span, DiagnosticCode.Z3Unavailable,
                    "Trivial postcondition lint skipped: Z3 is unavailable.");
        }

        if (!attemptFix)
        {
            return new LintResult
            {
                ParseSuccess = true,
                ParseErrors = new List<string>(),
                Issues = issues,
                OriginalContent = source,
                FixedContent = source,
                Diagnostics = diagnostics,
                Ast = ast,
                Snapshot = snapshot
            };
        }

        var formatResult = new CalorFormatter().FormatSource(source, filePath);
        if (!formatResult.Success)
        {
            var reason = formatResult.Errors.FirstOrDefault()
                ?? "Safe formatting failed.";
            diagnostics.ReportError(
                TextSpan.Empty,
                DiagnosticCode.LintProcessingError,
                reason);
            return new LintResult
            {
                ParseSuccess = true,
                ParseErrors = new List<string>(),
                Issues = issues,
                OriginalContent = source,
                FixedContent = source,
                Diagnostics = diagnostics,
                Ast = ast,
                ProcessingError = reason,
                Snapshot = snapshot
            };
        }

        string? fixSuppressedReason = null;
        if (formatResult.UsedConservativeFallback)
        {
            fixSuppressedReason = formatResult.ConservativeFallbackReason
                ?? "Source is unsupported by the safe formatting gates.";
            diagnostics.ReportWarning(
                TextSpan.Empty,
                DiagnosticCode.FormatConservativeFallback,
                fixSuppressedReason);
        }

        var fixedContent = formatResult.Formatted;
        if (fixSuppressedReason == null)
            fixedContent = DiagnosticFixes.Repair(fixedContent, filePath,
                new CompilationOptions(), out _, out _);

        return new LintResult
        {
            ParseSuccess = true,
            ParseErrors = new List<string>(),
            Issues = issues,
            OriginalContent = source,
            FixedContent = fixedContent,
            Diagnostics = diagnostics,
            Ast = ast,
            FixSuppressedReason = fixSuppressedReason,
            HasCanonicalEdits = fixedContent != formatResult.Formatted,
            Snapshot = snapshot
        };
    }

    private sealed class LintResult
    {
        public bool ParseSuccess { get; init; }
        public required List<string> ParseErrors { get; init; }
        public required List<LintIssue> Issues { get; init; }
        public required string OriginalContent { get; init; }
        public required string FixedContent { get; init; }
        public required DiagnosticBag Diagnostics { get; init; }
        public SourceFileSnapshot? Snapshot { get; init; }
        public string? ProcessingError { get; init; }
        public string? FixSuppressedReason { get; init; }
        public bool HasCanonicalEdits { get; init; }

        /// <summary>Parsed module when parsing succeeded; feeds declaration-ID resolution.</summary>
        public Ast.ModuleNode? Ast { get; init; }
    }

    private sealed record LintIssue(int Line, string Code, string Message);
}
