using System.CommandLine;
using System.Diagnostics;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Commands;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Init;
using Calor.Compiler.Mcp;
using Calor.Compiler.Parsing;
using Calor.Compiler.Telemetry;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using TelemetrySchema = Calor.Compiler.Telemetry.CalorTelemetry.TelemetrySchema;
using LanguageVersion = Microsoft.CodeAnalysis.CSharp.LanguageVersion;
using LanguageVersionFacts = Microsoft.CodeAnalysis.CSharp.LanguageVersionFacts;

namespace Calor.Compiler;

public class Program
{
    public static async Task<int> Main(string[] args)
    {
        // The root compile command (options first, with an input) binds every program that
        // parses, and binding needs Roslyn: start JIT-compiling that path now, in parallel
        // with the work before it. Output does not depend on it (see StartWarmUp).
        if (args.Length > 0 && args[0].StartsWith('-')
            && args.Any(arg => arg is "-i" or "--input" || arg.StartsWith("--input=", StringComparison.Ordinal)))
        {
            _ = Binding.Metadata.MetadataContext.StartWarmUp();
        }

        var (rootCommand, noTelemetryOption, telemetryPreviewOption) = CreateRootCommand();

        // Parse telemetry options through System.CommandLine so every accepted
        // delimiter/form has the same behavior as command execution.
        var earlyParseResult = ParseCommand(rootCommand, args);
        var noTelemetryEarly = earlyParseResult.GetValue(noTelemetryOption)
            || earlyParseResult.CommandResult.Command.Name == "classify-change";
        var telemetryPreviewEarly = earlyParseResult.GetValue(telemetryPreviewOption);
        if (!CalorTelemetry.IsInitialized || telemetryPreviewEarly)
        {
            CalorTelemetry.Initialize(noTelemetryEarly, telemetryPreviewEarly);
        }
        if (CalorTelemetry.IsInitialized)
        {
            CalorTelemetry.Instance.TrackSessionStarted();
        }

        var result = await earlyParseResult.InvokeAsync();

        if (CalorTelemetry.IsInitialized)
        {
            CalorTelemetry.Instance.TrackSessionEnded();
            CalorTelemetry.Instance.Flush();
        }

        return result;
    }

    internal static ParseResult ParseCommand(RootCommand root, string[] args)
    {
        var result = root.Parse(args);
        // Hidden suppresses direct help too. Only hide these commands for the root listing.
        foreach (var command in root.Subcommands)
        {
            if (command.Name is "benchmark" or "evaluation" or "self-test" or "self-check" or "coverage" or "feature-check")
                command.Hidden = result.CommandResult.Command == root;
        }
        return result;
    }

    internal static (RootCommand Root, Option<bool> NoTelemetry, Option<bool> TelemetryPreview) CreateRootCommand()
    {
        var inputOption = new Option<FileInfo[]>("--input", "-i")
        {
            Description = "The Calor source file(s) to compile. Pass multiple files to enable cross-module effect enforcement.",
            Arity = ArgumentArity.OneOrMore
        };

        var outputOption = new Option<FileInfo>("--output", "-o")
        {
            Description = "The output C# file path"
        };

        var referenceOption = new Option<FileInfo[]>("--reference", "-r")
        {
            Description = "Assembly reference: calls on its types bind to their metadata, and generated C# is validated against it (repeatable)",
            Arity = ArgumentArity.ZeroOrMore
        };

        var verboseOption = new Option<bool>("--verbose", "-v")
        {
            Description = "Enable verbose output"
        };

        var strictApiOption = new Option<bool>("--strict-api")
        {
            Description = "Enable strict API mode: requires /// breaking metadata for public API changes"
        };

        var requireDocsOption = new Option<bool>("--require-docs")
        {
            Description = "Require documentation on public functions and types"
        };

        var enforceEffectsOption = new Option<bool>("--enforce-effects")
        {
            Description = "Enforce effect declarations (default: true as of v0.11; use --no-enforce-effects to opt out)",
            DefaultValueFactory = _ => true
        };

        var noEnforceEffectsOption = new Option<bool>("--no-enforce-effects")
        {
            Description = "Disable effect enforcement (opt out of the v0.11 default-on behavior)",
            DefaultValueFactory = _ => false
        };

        // Opt-out for the v0.12 default-on type checker, matching the shape the repo already
        // uses for --no-enforce-effects (v0.11) and --no-strict-bind-inference (v0.6.3). A
        // default flip that rejects previously-compiling programs needs an escape hatch; v0.12
        // shipped the flip without one until this was caught in release review.
        var noTypeCheckOption = new Option<bool>("--no-type-check")
        {
            Description = "Disable the type checker (opt out of the v0.12 default-on behavior)",
            DefaultValueFactory = _ => false
        };

        var transpileOnlyOption = new Option<bool>("--transpile-only")
        {
            Description = "UNSAFE: emit C# without type checking or Roslyn validation; no validated-success claim or incremental cache entry is produced",
            DefaultValueFactory = _ => false
        };

        var noImplicitSystemOption = new Option<bool>("--no-implicit-system")
        {
            Description = "Validate standalone, without the default System-only project import"
        };

        var nullableOption = new Option<string>("--nullable")
        {
            Description = "The project's Nullable value (enable, warnings, annotations or disable; empty means disable). " +
                          "Whole-file preserved C# compiles in this context",
            DefaultValueFactory = _ => ""
        };
        nullableOption.Validators.Add(result =>
        {
            if (!PreservedSourceNullableContext.TryParseProjectValue(result.GetValueOrDefault<string>(), out _))
            {
                result.AddError("--nullable must be enable, warnings, annotations, disable or empty");
            }
        });

        var languageVersionOption = new Option<string>("--language-version")
        {
            Description = "C# language version for generation and validation (unions require 15 or later)"
        };
        languageVersionOption.Validators.Add(result =>
        {
            if (!LanguageVersionFacts.TryParse(result.GetValueOrDefault<string>(), out _))
                result.AddError("--language-version must be a recognized C# language version, such as 15.");
        });

        var strictEffectsOption = new Option<bool>("--strict-effects")
        {
            Description = "Promote unknown external call warnings (Calor0411) to errors",
            DefaultValueFactory = _ => false
        };

        var permissiveEffectsOption = new Option<bool>("--permissive-effects")
        {
            Description = "Permissive effect mode: unknown calls assumed pure, forbidden effects demoted to warnings. Designed for converted code.",
            DefaultValueFactory = _ => false
        };

        var contractModeOption = new Option<string>("--contract-mode")
        {
            Description = "Contract enforcement mode: off, debug, or release (default: debug)",
            DefaultValueFactory = _ => "debug"
        };

        var verifyOption = new Option<bool>("--verify")
        {
            Description = "Enable static contract verification with Z3 SMT solver"
        };

        var elideProvenGuardsOption = new Option<bool>("--elide-proven-guards")
        {
            Description = "Drop runtime contract guards on clean Proven verdicts (default since v0.15 — roadmap §4.5; accepted for compatibility). Use --keep-proven-guards to opt out.",
            DefaultValueFactory = _ => true
        };

        var keepProvenGuardsOption = new Option<bool>("--keep-proven-guards", "--no-elide-proven-guards")
        {
            Description = "Keep every runtime contract guard even when Z3 proves the contract (opts out of the v0.15 default elision; verification stays diagnostic)",
            DefaultValueFactory = _ => false
        };

        var cacheOption = new Option<bool>("--cache")
        {
            Description = "Enable the incremental-build cache (.calor-build-state.json next to the outputs): unchanged files are skipped and report 'Up-to-date (cached)'. Opt-in for plain compiles; 'calor watch' always caches."
        };

        var noCacheOption = new Option<bool>("--no-cache")
        {
            Description = "Disable caching (verification results and the incremental-build cache; overrides --cache)"
        };

        var clearCacheOption = new Option<bool>("--clear-cache")
        {
            Description = "Clear caches before compiling (verification cache and .calor-build-state.json)"
        };

        var verificationTimeoutOption = new Option<int>("--verification-timeout")
        {
            Description = "Z3 solver timeout per contract in milliseconds (default: 5000)",
            DefaultValueFactory = _ => (int)VerificationOptions.DefaultTimeoutMs
        };
        verificationTimeoutOption.Validators.Add(result =>
        {
            var value = result.GetValueOrDefault<int>();
            if (value <= 0)
            {
                result.AddError("Verification timeout must be a positive integer");
            }
        });

        var noTelemetryOption = new Option<bool>("--no-telemetry")
        {
            Description = "Force-disable anonymous usage telemetry (telemetry is OPT-IN and off " +
                         "by default; it activates only when CALOR_TELEMETRY=1 is set — see docs/telemetry.md)"
        };

        var telemetryPreviewOption = new Option<bool>("--telemetry-preview")
        {
            Description = "Print schema-approved telemetry payloads locally to stderr without network transmission"
        };

        var analyzeOption = new Option<bool>("--analyze")
        {
            Description = "Enable advanced verification analyses (dataflow, bug patterns, taint tracking)"
        };

        var allFindingsOption = new Option<bool>("--all-findings")
        {
            Description = "Report all analysis findings including inconclusive and low-confidence results (default: only report verified findings)"
        };

        var strictBindInferenceOption = new Option<bool>("--strict-bind-inference")
        {
            Description = "Enable strict bind-inference diagnostics Calor0251-0253 (null/none, generic factory, ambiguous-numeric). Default-on as of v0.6.3.",
            DefaultValueFactory = _ => true
        };

        var noStrictBindInferenceOption = new Option<bool>("--no-strict-bind-inference")
        {
            Description = "Disable the strict bind-inference diagnostics Calor0251-0253 (opt-out of the v0.6.3 default).",
            DefaultValueFactory = _ => false
        };

        var experimentalOption = new Option<string[]>("--experimental")
        {
            Description = "Enable an experimental feature flag (repeatable). Flag names are defined in docs/experiments/registry.json. Unknown flags are accepted silently.",
            Arity = ArgumentArity.ZeroOrMore
        };

        var formatOption = new Option<string>("--format", "-f")
        {
            Description = "Diagnostic output format: text (human-readable, stderr), json, or sarif (machine-readable, stdout)",
            DefaultValueFactory = _ => "text"
        };
        formatOption.AcceptOnlyFromAmong("text", "json", "sarif");

        var rootCommand = new RootCommand("Calor Compiler - Compiles Calor source to C# and migrates between languages")
        {
            inputOption,
            outputOption,
            referenceOption,
            verboseOption,
            strictApiOption,
            requireDocsOption,
            enforceEffectsOption,
            noEnforceEffectsOption,
            noTypeCheckOption,
            transpileOnlyOption,
            noImplicitSystemOption,
            nullableOption,
            languageVersionOption,
            strictEffectsOption,
            permissiveEffectsOption,
            contractModeOption,
            verifyOption,
            elideProvenGuardsOption,
            keepProvenGuardsOption,
            cacheOption,
            noCacheOption,
            clearCacheOption,
            verificationTimeoutOption,
            analyzeOption,
            allFindingsOption,
            strictBindInferenceOption,
            noStrictBindInferenceOption,
            experimentalOption,
            formatOption
        };
        noTelemetryOption.Recursive = true;
        telemetryPreviewOption.Recursive = true;
        rootCommand.Options.Add(noTelemetryOption);
        rootCommand.Options.Add(telemetryPreviewOption);

        // RootCommand registers --help and --version first; move them last (version, then
        // help) so every help screen lists them after the command's own options, as the
        // beta4 parser did.
        var helpOption = rootCommand.Options.OfType<System.CommandLine.Help.HelpOption>().Single();
        var versionOption = rootCommand.Options.OfType<VersionOption>().Single();
        rootCommand.Options.Remove(helpOption);
        rootCommand.Options.Remove(versionOption);
        rootCommand.Options.Add(versionOption);
        rootCommand.Options.Add(helpOption);

        // The beta4 default pipeline also honored [env:NAME=VALUE] and a parse-diagram
        // directive; 2.0 registers only [suggest] by default and renames [parse] to [diagram].
        rootCommand.Directives.Add(new EnvironmentVariablesDirective());
        rootCommand.Directives.Add(new DiagramDirective());

        // Legacy compile handler (when --input is provided)
        rootCommand.SetAction(async (parseResult, cancellationToken) =>
        {
            var exitCode = 0;
            var telemetry = CalorTelemetry.IsInitialized ? CalorTelemetry.Instance : null;
            telemetry?.SetCommand("compile");

            var sw = Stopwatch.StartNew();
            var input = parseResult.GetValue(inputOption);

            // Discover .calor/config.json for coding agent telemetry (use first input for discovery)
            if (telemetry != null && input != null && input.Length > 0)
            {
                var discovered = CalorConfigManager.Discover(input[0].FullName);
                telemetry.SetAgents(CalorConfigManager.GetAgentString(discovered?.Config));
            }
            var output = parseResult.GetValue(outputOption);
            var references = parseResult.GetValue(referenceOption)
                ?? Array.Empty<FileInfo>();
            var verbose = parseResult.GetValue(verboseOption);
            var strictApi = parseResult.GetValue(strictApiOption);
            var requireDocs = parseResult.GetValue(requireDocsOption);
            var enforceEffects = parseResult.GetValue(enforceEffectsOption);
            var noEnforceEffects = parseResult.GetValue(noEnforceEffectsOption);
            // --no-enforce-effects always wins over the default-on behavior (D-W2.5)
            if (noEnforceEffects) enforceEffects = false;
            var noTypeCheck = parseResult.GetValue(noTypeCheckOption);
            var transpileOnly = parseResult.GetValue(transpileOnlyOption);
            var strictEffects = parseResult.GetValue(strictEffectsOption);
            var permissiveEffects = parseResult.GetValue(permissiveEffectsOption);
            var contractMode = parseResult.GetValue(contractModeOption) ?? "debug";
            var verify = parseResult.GetValue(verifyOption);
            // v0.15 (roadmap §4.5): elision is the default. --keep-proven-guards is the
            // opt-out; --elide-proven-guards is still accepted (a no-op default) so
            // v0.13/v0.14 command lines keep working.
            var keepProvenGuards = parseResult.GetValue(keepProvenGuardsOption);
            var elideProvenGuards = parseResult.GetValue(elideProvenGuardsOption) && !keepProvenGuards;
            var elisionFlagGiven = parseResult.GetResult(keepProvenGuardsOption) is { Implicit: false }
                ? "--keep-proven-guards"
                : parseResult.GetResult(elideProvenGuardsOption) is { Implicit: false }
                    ? "--elide-proven-guards"
                    : null;
            var cache = parseResult.GetValue(cacheOption);
            var noCache = parseResult.GetValue(noCacheOption);
            var clearCache = parseResult.GetValue(clearCacheOption);
            var verificationTimeout = parseResult.GetValue(verificationTimeoutOption);
            var analyze = parseResult.GetValue(analyzeOption);
            var allFindings = parseResult.GetValue(allFindingsOption);
            var strictBindInference = parseResult.GetValue(strictBindInferenceOption);
            var noStrictBindInference = parseResult.GetValue(noStrictBindInferenceOption);
            // --no-strict-bind-inference always wins over the default
            if (noStrictBindInference) strictBindInference = false;
            var experimental = parseResult.GetValue(experimentalOption) ?? Array.Empty<string>();
            var format = parseResult.GetValue(formatOption) ?? "text";
            PreservedSourceNullableContext.TryParseProjectValue(
                parseResult.GetValue(nullableOption), out var projectNullableContext);
            LanguageVersionFacts.TryParse(parseResult.GetValue(languageVersionOption), out var languageVersion);

            telemetry?.TrackEvent("CompileOptions", new Dictionary<string, string>
            {
                ["strictApi"] = strictApi.ToString(),
                ["transpileOnly"] = transpileOnly.ToString(),
                ["requireDocs"] = requireDocs.ToString(),
                ["enforceEffects"] = enforceEffects.ToString(),
                ["strictEffects"] = strictEffects.ToString(),
                ["permissiveEffects"] = permissiveEffects.ToString(),
                ["contractMode"] = contractMode,
                ["verify"] = verify.ToString(),
                ["noCache"] = noCache.ToString(),
                ["verificationTimeout"] = verificationTimeout.ToString(),
                ["analyze"] = analyze.ToString(),
                ["strictBindInference"] = strictBindInference.ToString(),
                ["experimentalFlagCount"] = experimental.Length.ToString()
            });

            try
            {
                exitCode = await CompileAsync(input, output, references, verbose, strictApi, requireDocs, enforceEffects, noTypeCheck, transpileOnly, strictEffects, permissiveEffects, contractMode, verify, cache, noCache, clearCache, verificationTimeout, analyze, allFindings, experimental, strictBindInference, format, elideProvenGuards, elisionFlagGiven, !parseResult.GetValue(noImplicitSystemOption), projectNullableContext, languageVersion);
            }
            catch (Exception ex)
            {
                telemetry?.TrackException(ex);
                throw;
            }
            finally
            {
                sw.Stop();
                telemetry?.TrackCommand("compile", exitCode, new Dictionary<string, string>
                {
                    ["durationMs"] = sw.ElapsedMilliseconds.ToString()
                });

                if (exitCode != 0)
                {
                    IssueReporter.PromptForIssue(telemetry?.OperationId ?? "unknown", "compile",
                        "Compilation failed (see errors above)");
                }
            }

            return exitCode;
        });

        // System.CommandLine lists commands in registration order. Lead with the first-run path.
        rootCommand.Subcommands.Add(ConvertCommand.Create());
        rootCommand.Subcommands.Add(MigrateCommand.Create());
        rootCommand.Subcommands.Add(IdsCommand.Create());
        rootCommand.Subcommands.Add(ClassifyChangeCommand.Create());
        rootCommand.Subcommands.Add(VerifyCommand.Create());

        rootCommand.Subcommands.Add(BenchmarkCommand.Create());
        rootCommand.Subcommands.Add(InitCommand.Create());
        rootCommand.Subcommands.Add(FormatCommand.Create());
        rootCommand.Subcommands.Add(RenameCommand.Create());
        rootCommand.Subcommands.Add(IndexCommand.Create());
        rootCommand.Subcommands.Add(QueryCommand.Create());
        rootCommand.Subcommands.Add(LintCommand.Create());
        rootCommand.Subcommands.Add(AssessCommand.Create());
        rootCommand.Subcommands.Add(AnalyzeConvertibilityCommand.Create());
        rootCommand.Subcommands.Add(HookCommand.Create());
        rootCommand.Subcommands.Add(FixCommand.Create());
        rootCommand.Subcommands.Add(EffectsCommand.Create());
        rootCommand.Subcommands.Add(ImportCommand.Create());
        rootCommand.Subcommands.Add(ReviewPacketCommand.Create());
        rootCommand.Subcommands.Add(LspCommand.Create());
        rootCommand.Subcommands.Add(McpCommand.Create());
        var primer = new Command("primer", "Print the Calor syntax primer");
        primer.SetAction(_ => Console.Write(McpMessageHandler.GetPrimerContentPublic()));
        rootCommand.Subcommands.Add(primer);
        rootCommand.Subcommands.Add(FeatureCheckCommand.Create());
        rootCommand.Subcommands.Add(CoverageCommand.Create());
        rootCommand.Subcommands.Add(SelfTestCommand.Create());
        rootCommand.Subcommands.Add(SelfCheckCommand.Create());
        rootCommand.Subcommands.Add(EvaluationCommand.Create());
        rootCommand.Subcommands.Add(RunCommand.Create());
        rootCommand.Subcommands.Add(TestCommand.Create());
        rootCommand.Subcommands.Add(TestCommand.CreateLoop());
        rootCommand.Subcommands.Add(WatchCommand.Create());

        return (rootCommand, noTelemetryOption, telemetryPreviewOption);
    }

    private static Task<int> CompileAsync(FileInfo[]? input, FileInfo? output, FileInfo[] references, bool verbose, bool strictApi, bool requireDocs, bool enforceEffects, bool noTypeCheck, bool transpileOnly, bool strictEffects, bool permissiveEffects, string contractMode, bool verify, bool cache, bool noCache, bool clearCache, int verificationTimeout, bool analyze, bool allFindings = false, string[]? experimentalFlags = null, bool strictBindInference = true, string format = "text", bool elideProvenGuards = true, string? elisionFlagGiven = null, bool includeImplicitSystemUsing = true, Microsoft.CodeAnalysis.NullableContextOptions projectNullableContext = Microsoft.CodeAnalysis.NullableContextOptions.Disable, LanguageVersion languageVersion = LanguageVersion.Default)
        => Task.FromResult(CompileCore(input, output, references, verbose, strictApi, requireDocs, enforceEffects, noTypeCheck, transpileOnly, strictEffects, permissiveEffects, contractMode, verify, cache, noCache, clearCache, verificationTimeout, analyze, allFindings, experimentalFlags, strictBindInference, format, elideProvenGuards, elisionFlagGiven, includeImplicitSystemUsing, projectNullableContext, languageVersion));

    private static int CompileCore(FileInfo[]? input, FileInfo? output, FileInfo[] references, bool verbose, bool strictApi, bool requireDocs, bool enforceEffects, bool noTypeCheck, bool transpileOnly, bool strictEffects, bool permissiveEffects, string contractMode, bool verify, bool cache, bool noCache, bool clearCache, int verificationTimeout, bool analyze, bool allFindings, string[]? experimentalFlags, bool strictBindInference, string format = "text", bool elideProvenGuards = true, string? elisionFlagGiven = null, bool includeImplicitSystemUsing = true, Microsoft.CodeAnalysis.NullableContextOptions projectNullableContext = Microsoft.CodeAnalysis.NullableContextOptions.Disable, LanguageVersion languageVersion = LanguageVersion.Default)
    {
        // Structured diagnostic output (--format json|sarif): diagnostics are
        // aggregated across files and serialized once through the shared
        // DiagnosticFormatter surface to stdout; human-oriented status messages
        // move to stderr so stdout stays machine-parseable.
        var structuredOutput = !format.Equals("text", StringComparison.OrdinalIgnoreCase);
        var diagnosticSink = structuredOutput ? new DiagnosticBag() : null;
        var declarationIds = structuredOutput ? new Ids.DeclarationIdResolver() : null;

        // Only an explicitly written flag earns the warning: elision is the default
        // (v0.15), so a bare `calor compile` without --verify must stay quiet.
        if (elisionFlagGiven is not null && !verify)
        {
            Console.Error.WriteLine(
                $"warning: {elisionFlagGiven} has no effect without --verify " +
                "(there are no verification verdicts to elide on).");
        }
        var structuredEmitted = false;

        // In structured mode a JSON/SARIF document is ALWAYS emitted to stdout,
        // including early-exit error paths (missing input, usage errors, crashes),
        // so machine consumers never have to special-case an empty stdout.
        int Finish(int exitCode)
        {
            if (diagnosticSink != null && !structuredEmitted)
            {
                structuredEmitted = true;
                Console.WriteLine(DiagnosticFormatterFactory.Create(format, declarationIds).Format(diagnosticSink));
            }
            return exitCode;
        }

        try
        {
            // If no input provided, show help. In structured mode the help text
            // goes to stderr so stdout stays reserved for the (empty) document.
            if (input == null || input.Length == 0)
            {
                var helpOut = structuredOutput ? Console.Error : Console.Out;
                WriteHelp(helpOut);
                return Finish(0);
            }

            var anyMissing = false;
            foreach (var file in input)
            {
                if (!file.Exists)
                {
                    diagnosticSink?.Add(new Diagnostic(
                        DiagnosticCode.CliInputNotFound,
                        $"Input file not found: {file.FullName}",
                        new TextSpan(0, 0, 1, 1),
                        DiagnosticSeverity.Error,
                        file.FullName));
                    Console.Error.WriteLine($"Error: Input file not found: {file.FullName}");
                    anyMissing = true;
                }
            }
            foreach (var reference in references)
            {
                if (!reference.Exists)
                {
                    diagnosticSink?.Add(new Diagnostic(
                        DiagnosticCode.CliInputNotFound,
                        $"Reference assembly not found: {reference.FullName}",
                        new TextSpan(0, 0, 1, 1),
                        DiagnosticSeverity.Error,
                        reference.FullName));
                    Console.Error.WriteLine(
                        $"Error: Reference assembly not found: {reference.FullName}");
                    anyMissing = true;
                }
            }
            if (anyMissing)
            {
                return Finish(1);
            }

            if (output != null && input.Length > 1)
            {
                const string usageError = "--output is only supported when compiling a single file. When passing multiple --input files, generated .g.cs files are written alongside each input.";
                diagnosticSink?.Add(new Diagnostic(
                    DiagnosticCode.CliUsageError,
                    usageError,
                    new TextSpan(0, 0, 1, 1),
                    DiagnosticSeverity.Error));
                Console.Error.WriteLine($"Error: {usageError}");
                return Finish(1);
            }

            var parsedContractMode = CompilationDriver.ParseContractMode(contractMode);
            if (transpileOnly)
            {
                Console.Error.WriteLine(
                    "warning: --transpile-only is unsafe; generated C# is not type-checked or Roslyn-validated and will not be cached.");
            }

            // Incremental-build cache (.calor-build-state.json next to the outputs):
            // OPT-IN via --cache for plain compiles (calor watch always caches —
            // incrementality is its point). Only active for the default output
            // layout (.g.cs alongside each input); --output redirects the single
            // output elsewhere, so it stays uncached. --no-cache is the explicit
            // off switch (and overrides --cache); --clear-cache deletes the state
            // file either way.
            var enableTypeChecking = IsTypeCheckingEffectivelyEnabled(noTypeCheck, transpileOnly);
            CompilationDriver.DriverCacheSettings? buildCache = null;
            if (output == null)
            {
                var stateDirectory = Incremental.BuildStateCache.ComputeCommonDirectory(input);
                if (cache && !noCache && !transpileOnly)
                {
                    buildCache = new CompilationDriver.DriverCacheSettings(
                        stateDirectory,
                        BuildOptionsToken(strictApi, requireDocs, enforceEffects, enableTypeChecking, strictEffects,
                            permissiveEffects, contractMode, verify, verificationTimeout, analyze,
                            allFindings, strictBindInference, experimentalFlags,
                            elideProvenGuards,
                            references.Select(reference =>
                                $"{reference.FullName}:{Incremental.BuildStateCache.ComputeFileHash(reference.FullName)}"),
                            includeImplicitSystemUsing,
                            projectNullableContext, languageVersion),
                        ClearFirst: clearCache,
                        OutputPathFor: file => Path.ChangeExtension(file.FullName, ".g.cs"));
                }
                else if (clearCache)
                {
                    Incremental.BuildStateCache.Delete(stateDirectory);
                }
            }

            Ids.DeclarationIdentityStore.SyncActiveInputs(input.Select(file => file.FullName));
            foreach (var file in input)
            {
                foreach (var warning in Migration.ConversionReceipt.StaleWarnings(file.FullName))
                {
                    if (diagnosticSink == null) Console.Error.WriteLine(warning);
                    else diagnosticSink.Add(warning);
                }
            }
            var driverResult = CompilationDriver.CompileAll(
                input,
                file =>
                {
                    var cacheOptions = new VerificationCacheOptions
                    {
                        Enabled = !noCache,
                        ClearBeforeVerification = clearCache,
                        ProjectDirectory = Path.GetDirectoryName(file.FullName)
                    };
                    return new CompilationOptions
                    {
                        Verbose = verbose,
                        // Keep stdout machine-parseable in structured mode:
                        // verbose phase messages go to stderr.
                        StatusWriter = structuredOutput ? Console.Error : null,
                        StrictApi = strictApi,
                        RequireDocs = requireDocs,
                        EnforceEffects = enforceEffects,
                        EnableTypeChecking = enableTypeChecking,
                        UnsafeTranspileOnly = transpileOnly,
                        IncludeImplicitSystemUsing = includeImplicitSystemUsing,
                        ProjectNullableContext = projectNullableContext,
                        TargetLanguageVersion = languageVersion,
                        ReferencedAssemblyPaths = references
                            .Select(reference => reference.FullName)
                            .ToList(),
                        StrictEffects = strictEffects,
                        UnknownCallPolicy = permissiveEffects ? UnknownCallPolicy.Permissive : UnknownCallPolicy.Strict,
                        ContractMode = parsedContractMode,
                        VerifyContracts = verify,
                        ElideProvenGuards = elideProvenGuards,
                        ProjectDirectory = Path.GetDirectoryName(file.FullName),
                        VerificationCacheOptions = cacheOptions,
                        VerificationTimeoutMs = (uint)verificationTimeout,
                        EnableVerificationAnalyses = analyze,
                        VerificationAnalysisOptions = analyze ? new Analysis.VerificationAnalysisOptions
                        {
                            BugPatternOptions = new Analysis.BugPatterns.BugPatternOptions
                            {
                                ReportOnlyVerified = !allFindings,
                                Z3TimeoutMs = (uint)verificationTimeout
                            },
                            // Taint findings are exploitable regardless of propagation
                            // distance. --all-findings controls other heuristic analyses,
                            // not source-to-sink taint reporting.
                            TaintOptions = new Analysis.Security.TaintAnalysisOptions()
                        } : null,
                        ExperimentalFlags = experimentalFlags != null && experimentalFlags.Length > 0
                            ? new ExperimentalFlags(experimentalFlags)
                            : ExperimentalFlags.None,
                        StrictBindInference = strictBindInference
                    };
                },
                // Cross-module enforcement always ran for the top-level compile
                // command (independent of --enforce-effects); preserved here.
                crossModuleEnforcement: true,
                crossModulePolicy: permissiveEffects ? UnknownCallPolicy.Permissive : UnknownCallPolicy.Strict,
                onCompiled: (file, result) =>
                {
                    // Determine output path
                    var outputPath = (output?.FullName)
                        ?? Path.ChangeExtension(file.FullName, ".g.cs");

                    // Ensure output directory exists
                    var outputDir = Path.GetDirectoryName(outputPath);
                    if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir))
                    {
                        Directory.CreateDirectory(outputDir);
                    }

                    var temporaryPath = outputPath + $".{Guid.NewGuid():N}.tmp";
                    try
                    {
                        File.WriteAllText(temporaryPath, result.GeneratedCode);
                        File.Move(temporaryPath, outputPath, overwrite: true);
                    }
                    finally
                    {
                        if (File.Exists(temporaryPath))
                            File.Delete(temporaryPath);
                    }

                    // In structured mode stdout is reserved for the serialized
                    // diagnostics; status messages go to stderr.
                    var statusOut = structuredOutput ? Console.Error : Console.Out;

                    if (verbose)
                    {
                        statusOut.WriteLine($"Output written to: {outputPath}");
                    }

                    if (verbose)
                        statusOut.WriteLine(transpileOnly
                            ? $"Unsafe transpilation output written: {outputPath}"
                            : $"Compilation successful: {outputPath}");
                },
                diagnosticSink: diagnosticSink,
                cache: buildCache,
                onSkipped: (file, outputPath) =>
                {
                    var statusOut = structuredOutput ? Console.Error : Console.Out;
                    if (verbose)
                        statusOut.WriteLine($"Up-to-date (cached): {outputPath}");
                },
                onAst: declarationIds != null
                    ? (file, source, ast) => declarationIds.AddFile(file.FullName, source, ast)
                    : null,
                onFailed: file =>
                {
                    var failedOutputPath = output?.FullName
                        ?? Path.ChangeExtension(file.FullName, ".g.cs");
                    if (File.Exists(failedOutputPath))
                        File.Delete(failedOutputPath);
                });

            if (!driverResult.AnyErrors && !verbose)
            {
                var statusOut = structuredOutput ? Console.Error : Console.Out;
                statusOut.WriteLine(transpileOnly
                    ? $"Unsafe transpilation output written: {input.Length} file(s)"
                    : driverResult.Compiled.Count == 0
                        ? $"Up-to-date (cached): {driverResult.Skipped.Count} file(s)"
                        : $"Compilation successful: {driverResult.Compiled.Count} compiled, {driverResult.Skipped.Count} cached");
            }
            return Finish(driverResult.AnyErrors ? 1 : 0);
        }
        catch (Ids.DeclarationIdentityParseException ex)
        {
            diagnosticSink?.AddRange(ex.Diagnostics);
            if (!structuredOutput)
                foreach (var diagnostic in ex.Diagnostics.Errors)
                    Console.Error.WriteLine(diagnostic);
            if (input != null && input.Any(file => file.FullName == ex.FilePath))
            {
                var failedOutput = output?.FullName ?? Path.ChangeExtension(ex.FilePath, ".g.cs");
                if (File.Exists(failedOutput)) File.Delete(failedOutput);
            }
            return Finish(1);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            diagnosticSink?.Add(new Diagnostic(
                DiagnosticCode.CliInternalError,
                $"Unhandled error: {ex.Message}",
                new TextSpan(0, 0, 1, 1),
                DiagnosticSeverity.Error));
            return Finish(1);
        }
    }

    /// <summary>
    /// Canonical token of every diagnostics-affecting compile option, folded into the
    /// incremental-build cache's options hash — flipping any of these invalidates all
    /// cached (skipped) files so their diagnostics are recomputed under the new option
    /// set. Presentation-only options (verbose, --format) are deliberately excluded.
    /// Shared by the top-level compile command and <c>calor watch</c>.
    /// </summary>
    internal static string BuildOptionsToken(bool strictApi, bool requireDocs, bool enforceEffects,
        bool enableTypeChecking,
        bool strictEffects, bool permissiveEffects, string contractMode, bool verify,
        int verificationTimeout, bool analyze, bool allFindings, bool strictBindInference,
        string[]? experimentalFlags,
        bool elideProvenGuards = true,
        IEnumerable<string>? referenceDescriptors = null,
        bool includeImplicitSystemUsing = true,
        Microsoft.CodeAnalysis.NullableContextOptions projectNullableContext =
            Microsoft.CodeAnalysis.NullableContextOptions.Disable,
        LanguageVersion languageVersion = LanguageVersion.Default)
    {
        var experimental = experimentalFlags == null
            ? ""
            : string.Join(",", experimentalFlags.OrderBy(f => f, StringComparer.Ordinal));
        var references = referenceDescriptors == null
            ? ""
            : string.Join(",", referenceDescriptors.Order(StringComparer.Ordinal));
        return $"strictApi:{strictApi}|requireDocs:{requireDocs}|enforceEffects:{enforceEffects}" +
               $"|enableTypeChecking:{enableTypeChecking}" +
               $"|implicitSystem:{includeImplicitSystemUsing}" +
               $"|nullable:{projectNullableContext}" +
               $"|languageVersion:{languageVersion}" +
               $"|strictEffects:{strictEffects}|permissiveEffects:{permissiveEffects}" +
               $"|contractMode:{contractMode.ToLowerInvariant()}|verify:{verify}" +
               $"|elideProvenGuards:{elideProvenGuards}" +
               $"|verificationTimeout:{verificationTimeout}|analyze:{analyze}|allFindings:{allFindings}" +
               $"|strictBindInference:{strictBindInference}|experimental:{experimental}" +
               $"|references:{references}";
    }

    internal static bool IsTypeCheckingEffectivelyEnabled(bool noTypeCheck, bool transpileOnly)
        => !transpileOnly && !noTypeCheck && CompilationOptions.TypeCheckingDefault;

    private static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Calor Compiler - Compiles Calor source to C# and migrates between languages");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  calor --input <file.calr> [--output <file.cs>]   Compile a single Calor file");
        writer.WriteLine("  calor --input <a.calr> --input <b.calr>          Compile multiple files with cross-module effect checking");
        writer.WriteLine("  calor watch <dir|files>                          Watch sources and recompile incrementally on change");
        writer.WriteLine("  calor convert <file>                             Convert between C# and Calor");
        writer.WriteLine("  calor migrate <project>                          Migrate entire project");
        writer.WriteLine("  calor assess <directory>                         Assess C# for migration potential");
        writer.WriteLine("  calor benchmark [options]                        Compare token economics");
        writer.WriteLine("  calor init --ai <agent>                          Initialize for AI coding agents");
        writer.WriteLine("  calor primer                                     Print the Calor syntax primer");
        writer.WriteLine("  calor format <files>                             Format Calor source files");
        writer.WriteLine("  calor feature-check <feature>                    Check C# feature support");
        writer.WriteLine("  calor coverage <file>                            Analyze C# file for conversion coverage");
        writer.WriteLine();
        writer.WriteLine("Strictness options:");
        writer.WriteLine("  --strict-api      Require /// breaking metadata for public API changes");
        writer.WriteLine("  --require-docs    Require documentation on public functions");
        writer.WriteLine("  --enforce-effects Enforce effect declarations (default: true as of v0.11)");
        writer.WriteLine("  --no-enforce-effects  Disable effect enforcement (opt-out)");
        writer.WriteLine("  --strict-effects  Promote unknown external call warnings to errors");
        writer.WriteLine("  --permissive-effects  Permissive mode for converted code (suppress effect errors)");
        writer.WriteLine("  --contract-mode   Contract mode: off, debug, release (default: debug)");
        writer.WriteLine("  --verify          Enable static contract verification with Z3");
        writer.WriteLine("  --verification-timeout  Z3 solver timeout per contract in ms (default: 5000)");
        writer.WriteLine("  --analyze         Enable advanced analyses (dataflow, bugs, taint)");
        writer.WriteLine("  --cache           Enable the incremental-build cache (skip unchanged files; opt-in)");
        writer.WriteLine("  --no-cache        Disable caching (verification results and incremental builds)");
        writer.WriteLine("  --clear-cache     Clear caches before compiling (verification + build state)");
        writer.WriteLine("  --format          Diagnostic output format: text, json, sarif (default: text)");
        writer.WriteLine();
        writer.WriteLine("Run 'calor --help' for more information.");
    }

    /// <summary>
    /// Compile Calor source with default options.
    /// </summary>
    public static CompilationResult Compile(string source, string? filePath = null, bool verbose = false)
    {
        return Compile(source, filePath, new CompilationOptions { Verbose = verbose });
    }

    /// <summary>
    /// Verbose status line written once the effect enforcement pass has run. Tests that
    /// need an exact witness that the pass was reached (diagnostic code bands overlap
    /// across phases, so they are not one) match on this constant.
    /// </summary>
    internal const string EffectEnforcementCompletedStatus = "Effect enforcement completed";

    /// <summary>
    /// Compile Calor source with full options.
    /// </summary>
    public static CompilationResult Compile(string source, string? filePath, CompilationOptions options)
    {
        // Every binder this compilation creates loads the explicit references
        // into its metadata view, next to the manifest's System.* set.
        using var metadataReferences = Binding.Metadata.MetadataContext.UseReferences(
            options.ReferencedAssemblyPaths);
        using var buildConfiguration = Analysis.CallGraphAnalysis.UseBuildConfiguration(
            options.PreprocessorSymbols);
        var diagnostics = new DiagnosticBag();
        diagnostics.SetFilePath(filePath);
        var telemetry = CalorTelemetry.IsInitialized ? CalorTelemetry.Instance : null;
        var phaseSw = new Stopwatch();

        // Verbose/status messages go through the configurable status writer so
        // structured output modes can keep stdout machine-parseable.
        var status = options.StatusWriter ?? Console.Out;

        // Experimental pilot flag — emits one info diagnostic per compilation when
        // the pilot-hello-world flag is enabled. Verifies end-to-end plumbing from
        // CLI (--experimental pilot-hello-world) and MSBuild (CalorExperimentalFlags)
        // through CompilationOptions.ExperimentalFlags. See Phase 0a of
        // docs/plans/calor-native-type-system-v2.md.
        if (options.ExperimentalFlags.IsEnabled("pilot-hello-world"))
        {
            diagnostics.ReportInfo(
                new Parsing.TextSpan(0, 0, 1, 1),
                DiagnosticCode.ExperimentalFlagPilot,
                $"Experimental flag 'pilot-hello-world' is enabled; "
                + $"{options.ExperimentalFlags.Count} flag(s) set on this compilation. "
                + "This pilot flag is a plumbing probe — no feature behavior is gated on it.");
        }

        // Input profile telemetry (Phase 2)
        try
        {
            var inputProfile = TelemetryEnricher.AnalyzeInput(source);
            telemetry?.TrackInputProfile(inputProfile);
        }
        catch
        {
            // Never crash the CLI
        }

        // Lexical analysis
        phaseSw.Restart();
        var lexer = new Lexer(source, diagnostics);
        var tokens = lexer.TokenizeAllForParser();
        phaseSw.Stop();
        telemetry?.TrackPhase("Lexer", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors,
            new Dictionary<string, string> { ["tokenCount"] = tokens.Count.ToString() });

        if (options.Verbose)
        {
            status.WriteLine($"Lexer produced {tokens.Count} tokens");
        }

        if (diagnostics.HasErrors)
        {
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, null, "");
        }

        // Parsing
        phaseSw.Restart();
        var parser = new Parser(tokens, diagnostics);
        var ast = parser.Parse();
        RawCSharpFrame.ValidateInteropReasons(tokens, diagnostics);
        if (!diagnostics.HasErrors)
        {
            try
            {
                if (filePath != null && File.Exists(filePath) && File.ReadAllText(filePath) == source)
                    Ids.DeclarationIdentityStore.SyncIfRegistered(Path.GetFullPath(filePath));
                Ids.DeclarationIdentityStore.AttachIfRegistered(
                    filePath == null ? null : Path.GetFullPath(filePath), source, ast);
            }
            catch (Ids.DeclarationIdentityParseException ex)
            {
                diagnostics.AddRange(ex.Diagnostics);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                diagnostics.Report(ast.Span, DiagnosticCode.DeclarationIdentityUnavailable, ex.Message);
            }
        }
        phaseSw.Stop();
        telemetry?.TrackPhase("Parser", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

        if (options.Verbose)
        {
            status.WriteLine("Parsing completed successfully");
        }

        if (diagnostics.HasErrors)
        {
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, ast, "");
        }

        ContractVerifier.VerifyNamedRefinementPredicates(ast, diagnostics);
        if (diagnostics.HasErrors)
        {
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, ast, "");
        }

        CSharpEmitter.ValidateMatchExpressions(ast, diagnostics);
        if (diagnostics.HasErrors)
        {
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, ast, "");
        }

        // Bind once before type checking so identity-sensitive expression facts are available.
        // Route binding diagnostics at the existing semantic-validation boundary below.
        phaseSw.Restart();
        var bindingDiagnostics = new DiagnosticBag();
        bindingDiagnostics.SetFilePath(filePath);
        var binder = new Binder(bindingDiagnostics, filePath)
        {
            CrossModuleFunctionModules = options.CrossModuleFunctionModules,
            CrossModuleTypes = options.CrossModuleTypes,
            ProjectionContractMode = options.ContractMode,
            ObligationCalls = options.VerifyRefinements ? new(ReferenceEqualityComparer.Instance) : null
        };
        binder.Bind(ast);
        foreach (var span in binder.UnboundOldCalls)
            diagnostics.ReportError(span, DiagnosticCode.UnboundOldInPostcondition,
                "This call to 'old' in a postcondition binds to no declaration. 'old' in a '=>' "
                + "postcondition is reserved for the value of an expression on entry. Declare the "
                + "'old' you mean, or rename the call.");
        binder.ValidateCallableEffectRows(diagnostics);
        if (diagnostics.HasErrors)
        {
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, ast, "");
        }
        phaseSw.Stop();
        var semanticBindingMilliseconds = phaseSw.ElapsedMilliseconds;

        bool CanVerifyRejectedRuntimeQuantifier() =>
            (options.VerifyContracts || options.VerifyRefinements)
            && diagnostics.HasErrors
            && diagnostics.Errors.All(diagnostic =>
                diagnostic.Code == DiagnosticCode.QuantifierRuntimeLoweringUnsupported);

        // Type checking (optional)
        IReadOnlyDictionary<Ast.AstNode, TypeChecking.CalorType>? matchTargetTypes = null;
        if (options.EnableTypeChecking && !options.UnsafeTranspileOnly)
        {
            phaseSw.Restart();
            var typeChecker = new TypeChecking.TypeChecker(
                diagnostics, binder.BoundAwaits, binder.BoundSourceEnumConstants,
                binder.BoundSourceStaticFieldReads, binder.BoundMetadataConstants,
                bindingDiagnostics.Where(diagnostic =>
                    diagnostic.BindingContext?.Shape == BindingReceivingShape.Generic
                    && BindingDiagnosticPolicy.IsCompilationError(diagnostic))
                    .Select(diagnostic => diagnostic.Span).ToHashSet(),
                binder.BoundMetadataStaticFieldReads)
            {
                ProjectionContractMode = options.ContractMode
            };
            typeChecker.Check(ast);
            matchTargetTypes = typeChecker.MatchTargetTypes;
            phaseSw.Stop();
            telemetry?.TrackPhase("TypeChecker", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

            if (options.Verbose)
            {
                status.WriteLine("Type checking completed");
            }

            if (diagnostics.HasErrors && !CanVerifyRejectedRuntimeQuantifier())
            {
                // Suggestions do not activate binder-only errors or make their edits safe.
                diagnostics.ImportMatchingFixes(bindingDiagnostics.DiagnosticsWithFixes
                    .Where(fix => !fix.Fix.IsSafeToApply));
                TrackDiagnostics(telemetry, diagnostics);
                return new CompilationResult(diagnostics, ast, "");
            }
        }

        // Pattern exhaustiveness checking
        phaseSw.Restart();
        var patternChecker = new PatternChecker(diagnostics, matchTargetTypes: matchTargetTypes)
        {
            // "Warning in this edition": the outcome #1800 recorded for making the bool check
            // effective (docs/design/0.32-breaking-window.md). It may not become an error.
            // A declared union the binder recorded stays an error.
            NonExhaustiveSeverity = DiagnosticSeverity.Warning
        };
        patternChecker.Check(ast, binder.UnionMatches);
        phaseSw.Stop();
        telemetry?.TrackPhase("PatternChecker", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

        // Bind validation (Calor0250: §B requires type or initializer)
        phaseSw.Restart();
        var bindValidator = new BindValidationPass(diagnostics, source, options.StrictBindInference);
        bindValidator.Check(ast);
        phaseSw.Stop();
        telemetry?.TrackPhase("BindValidation", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

        // Return validation (Calor0205: value returned from a no-value owner).
        // Always-on hard error — runs regardless of EnableTypeChecking so the
        // generated C# never silently fails with CS0127/CS1622.
        phaseSw.Restart();
        var returnValidator = new ReturnValidationPass(diagnostics);
        returnValidator.Check(ast);
        phaseSw.Stop();
        telemetry?.TrackPhase("ReturnValidation", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

        if (diagnostics.HasErrors && !CanVerifyRejectedRuntimeQuantifier())
        {
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, ast, "");
        }

        // Always-on semantic binding. The binder is the authoritative source for
        // identity-sensitive correctness errors (undefined references, overload
        // resolution, static-context instance access, and related diagnostics).
        // Optional verification may bind again for its bound tree, so propagate
        // only compilation errors and deduplicate them through the shared policy.
        BindingDiagnosticPolicy.PropagateCompilationErrors(bindingDiagnostics, diagnostics);
        telemetry?.TrackPhase("SemanticBinding", semanticBindingMilliseconds, !diagnostics.HasErrors);

        if (options.Verbose)
        {
            status.WriteLine("Semantic binding completed");
        }

        if (diagnostics.HasErrors && !CanVerifyRejectedRuntimeQuantifier())
        {
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, ast, "");
        }

        // API strictness checking
        if (options.StrictApi || options.RequireDocs)
        {
            phaseSw.Restart();
            var apiOptions = new ApiStrictnessOptions
            {
                StrictApi = options.StrictApi,
                RequireDocs = options.RequireDocs
            };
            var apiChecker = new ApiStrictnessChecker(diagnostics, apiOptions);
            apiChecker.Check(ast);
            phaseSw.Stop();
            telemetry?.TrackPhase("ApiStrictness", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

            if (options.Verbose)
            {
                status.WriteLine("API strictness checking completed");
            }
        }

        // Contract inheritance checking
        phaseSw.Restart();
        using var contractInheritanceChecker = new ContractInheritanceChecker(
            diagnostics,
            useZ3: true,
            timeoutMs: options.VerificationTimeoutMs);
        var inheritanceResult = contractInheritanceChecker.Check(ast);
        phaseSw.Stop();
        telemetry?.TrackPhase("ContractInheritance", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

        if (options.Verbose)
        {
            status.WriteLine("Contract inheritance checking completed");
        }

        if (diagnostics.HasErrors && !CanVerifyRejectedRuntimeQuantifier())
        {
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, ast, "");
        }

        if (inheritanceResult.RuntimeContracts.Count > 0)
        {
            binder.Bind(ast, inheritanceResult);
            BindingDiagnosticPolicy.PropagateCompilationErrors(bindingDiagnostics, diagnostics);
        }

        // Charge the same effective contracts that runtime emission executes.
        if (options.EnforceEffects)
        {
            phaseSw.Restart();
            var sharedResolver = options.Context?.SharedEffectResolver;
            var enforcementPass = new EffectEnforcementPass(
                diagnostics,
                options.UnknownCallPolicy,
                resolver: sharedResolver,
                strictEffects: options.StrictEffects,
                projectDirectory: options.ProjectDirectory,
                crossModuleFunctionNames: options.CrossModuleFunctionModules?.Keys)
            {
                CrossModuleTypes = options.CrossModuleTypes,
                SourcePath = filePath,
                CrossModuleFunctionModules = options.CrossModuleFunctionModules,
                ProjectionContractMode = options.ContractMode
            };
            using (options.UnknownEffects?.Activate())
                enforcementPass.Enforce(ast, inheritanceResult);
            options.UnknownEffects?.Complete(enforcementPass, filePath);
            phaseSw.Stop();
            telemetry?.TrackPhase("EffectEnforcement", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);
            if (options.Verbose)
                status.WriteLine(EffectEnforcementCompletedStatus);
        }

        // A runtime-lowering refusal must not hide an explicitly requested static refusal.
        // It remains a compilation error, and this path never reaches code generation.
        var verifyRejectedRuntimeQuantifier = CanVerifyRejectedRuntimeQuantifier();
        if (diagnostics.HasErrors && !verifyRejectedRuntimeQuantifier)
        {
            // Every earlier error returned above, so these came from effect enforcement.
            // They must not hide contract type errors (a non-boolean precondition).
            new ContractVerifier(diagnostics, binder).Verify(ast);
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, ast, "");
        }

        // Contract semantic verification (type checking, reference validation for quantifiers, etc.)
        phaseSw.Restart();
        var contractVerifier = new ContractVerifier(diagnostics, binder);
        contractVerifier.Verify(ast);
        phaseSw.Stop();
        telemetry?.TrackPhase("ContractVerifier", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

        if (options.Verbose)
        {
            status.WriteLine("Contract semantic verification completed");
        }

        // Contract simplification pass
        phaseSw.Restart();
        var simplificationPass = new ContractSimplificationPass(diagnostics);
        ast = simplificationPass.Simplify(ast);
        phaseSw.Stop();
        telemetry?.TrackPhase("ContractSimplification", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

        if (options.Verbose)
        {
            status.WriteLine("Contract simplification completed");
        }

        if (verifyRejectedRuntimeQuantifier && !CanVerifyRejectedRuntimeQuantifier())
        {
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, ast, "");
        }

        // Refinement type obligation generation and verification (optional)
        if (options.VerifyRefinements)
        {
            phaseSw.Restart();
            var obligationTracker = new Verification.Obligations.ObligationTracker();
            var obligationGenerator = new Verification.Obligations.ObligationGenerator(obligationTracker);
            obligationGenerator.Generate(ast, binder, inheritanceResult);

            // Solve obligations with Z3 if available
            if (Verification.Z3.Z3ContextFactory.IsAvailable)
            {
                using var ctx = Verification.Z3.Z3ContextFactory.Create();
                using var solver = new Verification.Obligations.ObligationSolver(
                    ctx, options.VerificationTimeoutMs);
                solver.SolveAll(obligationTracker, ast, binder);
            }

            options.ObligationResults = obligationTracker;

            // Report diagnostics for obligation results using policy
            var obligationPolicy = options.ObligationPolicy;
            foreach (var obl in obligationTracker.Obligations)
            {
                var action = obligationPolicy.GetAction(obl);
                if (action == Verification.Obligations.ObligationAction.Ignore)
                    continue;

                var code = (obl.Status, obl.Kind) switch
                {
                    (Verification.Obligations.ObligationStatus.Discharged, Verification.Obligations.ObligationKind.ProofObligation) => DiagnosticCode.ProofObligationDischarged,
                    (Verification.Obligations.ObligationStatus.Discharged, _) => DiagnosticCode.ObligationDischarged,
                    (Verification.Obligations.ObligationStatus.Failed, Verification.Obligations.ObligationKind.ProofObligation) => DiagnosticCode.ProofObligationFailed,
                    (Verification.Obligations.ObligationStatus.Failed, _) => DiagnosticCode.ObligationFailed,
                    (Verification.Obligations.ObligationStatus.Timeout, _) => DiagnosticCode.ObligationTimeout,
                    (Verification.Obligations.ObligationStatus.Boundary, _) => DiagnosticCode.ObligationBoundary,
                    (Verification.Obligations.ObligationStatus.Unsupported, _) => DiagnosticCode.ObligationUnsupported,
                    _ => DiagnosticCode.ObligationUnsupported
                };

                var severity = Verification.Obligations.ObligationPolicy.IsError(action)
                    ? DiagnosticSeverity.Error
                    : action == Verification.Obligations.ObligationAction.WarnOnly
                        || action == Verification.Obligations.ObligationAction.WarnAndGuard
                        ? DiagnosticSeverity.Warning
                        : DiagnosticSeverity.Info;

                var message = obl.Status switch
                {
                    Verification.Obligations.ObligationStatus.Discharged
                        when obl.Outcome is { ElisionHeld: true } held =>
                        $"Obligation [{obl.Id}] {held.DisplayStatus}: {obl.Description}. Runtime check kept.",
                    Verification.Obligations.ObligationStatus.Discharged =>
                        $"Obligation [{obl.Id}] discharged: {obl.Description}",
                    Verification.Obligations.ObligationStatus.Failed =>
                        $"Obligation [{obl.Id}] failed: {obl.Description}. {obl.CounterexampleDescription}",
                    Verification.Obligations.ObligationStatus.Timeout =>
                        $"Obligation [{obl.Id}] timed out: {obl.Description}",
                    Verification.Obligations.ObligationStatus.Boundary =>
                        $"Obligation [{obl.Id}] is a boundary check: {obl.Description}",
                    _ =>
                        $"Obligation [{obl.Id}] unsupported: {obl.Description}. {obl.CounterexampleDescription}"
                };

                if (obl.Outcome is { } outcome && (outcome.ElisionHeld
                    || outcome.ModelDependencies.Any(m => m.Form == Verification.ProofModelRegistry.ScalarSsa)))
                    diagnostics.ReportVerification(obl.Span, code, message, severity, outcome);
                else
                    diagnostics.Report(obl.Span, code, message, severity);
            }

            phaseSw.Stop();
            telemetry?.TrackPhase("ObligationVerification", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

            if (options.Verbose)
            {
                var summary = obligationTracker.GetSummary();
                status.WriteLine($"Obligation verification: {summary.Total} total, " +
                    $"{summary.Discharged} discharged, {summary.Failed} failed, " +
                    $"{summary.Boundary} boundary, {summary.Timeout} timeout");
            }
        }

        // Static contract verification with Z3 (optional)
        if (options.VerifyContracts)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            phaseSw.Restart();
            var verificationOptions = new VerificationOptions
            {
                Verbose = options.Verbose,
                ElideProvenGuards = options.ElideProvenGuards && !verifyRejectedRuntimeQuantifier,
                TimeoutMs = options.VerificationTimeoutMs,
                CacheOptions = verifyRejectedRuntimeQuantifier
                    ? new VerificationCacheOptions { Enabled = false }
                    : options.VerificationCacheOptions ?? VerificationCacheOptions.Default,
                CancellationToken = options.CancellationToken
            };
            var verificationPass = new ContractVerificationPass(diagnostics, verificationOptions);
            options.VerificationResults = verificationPass.Verify(ast, binder);
            phaseSw.Stop();
            telemetry?.TrackPhase("Z3Verification", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

            if (options.Verbose)
            {
                status.WriteLine("Contract verification completed");
            }
        }

        // Advanced verification analyses (dataflow, bug patterns, taint tracking)
        if (options.EnableVerificationAnalyses)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            phaseSw.Restart();
            var analysisOptions = options.VerificationAnalysisOptions ?? Analysis.VerificationAnalysisOptions.Default;
            var analysisPass = new Analysis.VerificationAnalysisPass(diagnostics, analysisOptions);
            options.VerificationAnalysisResult = analysisPass.Analyze(ast);
            phaseSw.Stop();
            telemetry?.TrackPhase("VerificationAnalyses", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors,
                new Dictionary<string, string>
                {
                    ["functionsAnalyzed"] = options.VerificationAnalysisResult.FunctionsAnalyzed.ToString(),
                    ["bugPatternsFound"] = options.VerificationAnalysisResult.BugPatternsFound.ToString(),
                    ["taintVulnerabilities"] = options.VerificationAnalysisResult.TaintVulnerabilities.ToString()
                });

            if (options.Verbose)
            {
                status.WriteLine($"Verification analyses completed: {options.VerificationAnalysisResult.FunctionsAnalyzed} functions, " +
                    $"{options.VerificationAnalysisResult.BugPatternsFound} bug patterns, " +
                    $"{options.VerificationAnalysisResult.TaintVulnerabilities} taint issues");
            }
        }

        if (verifyRejectedRuntimeQuantifier)
        {
            TrackDiagnostics(telemetry, diagnostics);
            return new CompilationResult(diagnostics, ast, "");
        }

        // Code generation
        phaseSw.Restart();
        var emitter = new CSharpEmitter(
            options.ContractMode,
            options.VerificationResults,
            inheritanceResult,
            options.ObligationResults,
            diagnostics,
            options.ObligationPolicy)
        {
            ElideProvenGuards = options.ElideProvenGuards,
            ProjectNullableContext = options.ProjectNullableContext,
            TargetLanguageVersion = options.TargetLanguageVersion,
            PreservedSourcePath = filePath
        };
        emitter.CrossModuleFunctionModules = options.CrossModuleFunctionModules;
        if (options.EmitLineDirectives && !string.IsNullOrEmpty(filePath))
        {
            emitter.LineDirectiveFilePath = filePath;
        }
        var generatedCode = emitter.Emit(ast);
        phaseSw.Stop();
        telemetry?.TrackPhase("CodeGen", phaseSw.ElapsedMilliseconds, !diagnostics.HasErrors);

        if (options.Verbose && !diagnostics.HasErrors)
        {
            status.WriteLine("Code generation completed successfully");
        }

        if (!diagnostics.HasErrors &&
            !options.UnsafeTranspileOnly &&
            !options.DeferGeneratedOutputValidation)
        {
            var generatedPath = filePath == null
                ? "generated.g.cs"
                : Path.ChangeExtension(filePath, ".g.cs");
            var validation = GeneratedCSharpCompiler.Validate(
                [new GeneratedCSharpSource(generatedCode, generatedPath, filePath)],
                new GeneratedCSharpCompilationContext
                {
                    ReferencePaths = options.ReferencedAssemblyPaths,
                    IncludeImplicitSystemUsing = options.IncludeImplicitSystemUsing,
                    AllowUnsafe = options.AllowUnsafeCode,
                    LanguageVersion = options.TargetLanguageVersion,
                    NullableContextOptions = options.ProjectNullableContext
                });
            AddGeneratedOutputDiagnostics(validation, diagnostics, generatedPath);
        }

        if (!options.DeferGeneratedOutputValidation)
        {
            TrackCompilationOutcome(
                telemetry,
                diagnostics,
                validated: !options.UnsafeTranspileOnly);
        }

        TrackDiagnostics(telemetry, diagnostics);

        // Diagnostic co-occurrence telemetry (Phase 2)
        try
        {
            var codes = diagnostics.Select(d => d.Code).Where(c => !string.IsNullOrEmpty(c)).ToList();
            if (codes.Count > 1)
            {
                var pairs = TelemetryEnricher.AnalyzeCoOccurrence(codes);
                telemetry?.TrackDiagnosticCoOccurrence(pairs);
            }
        }
        catch
        {
            // Never crash the CLI
        }

        return new CompilationResult(diagnostics, ast, generatedCode);
    }

    internal static void AddGeneratedOutputDiagnostics(
        GeneratedCSharpValidation validation,
        DiagnosticBag diagnostics,
        string fallbackFilePath)
    {
        foreach (var roslynDiagnostic in validation.CompilationErrors)
        {
            var mapped = roslynDiagnostic.Location.IsInSource
                ? roslynDiagnostic.Location.GetMappedLineSpan()
                : default;
            var start = mapped.StartLinePosition;
            var filePath = !roslynDiagnostic.Location.IsInSource ||
                string.IsNullOrEmpty(mapped.Path)
                    ? fallbackFilePath
                    : mapped.Path;
            diagnostics.Add(new Diagnostic(
                DiagnosticCode.CodeGenCompilationError,
                $"Generated C# failed compilation ({roslynDiagnostic.Id}): {roslynDiagnostic.GetMessage()}",
                new TextSpan(0, 0, start.Line + 1, start.Character + 1),
                DiagnosticSeverity.Error,
                filePath));
        }
    }

    internal static void TrackCompilationOutcome(
        CalorTelemetry? telemetry,
        DiagnosticBag diagnostics,
        bool validated)
    {
        try
        {
            telemetry?.TrackCompilationOutcome(
                validated && !diagnostics.HasErrors,
                diagnostics.Errors.Count(),
                diagnostics.Warnings.Count());
        }
        catch
        {
            // Never crash the compiler for telemetry.
        }
    }

    internal static void TrackDiagnostics(CalorTelemetry? telemetry, DiagnosticBag diagnostics)
    {
        if (telemetry == null) return;

        foreach (var diag in diagnostics.Errors)
        {
            telemetry.TrackDiagnosticEvent(
                diag.Code, "Error", TelemetrySchema.GetDiagnosticCategory(diag.Code));
        }

        foreach (var diag in diagnostics.Warnings)
        {
            telemetry.TrackDiagnosticEvent(
                diag.Code, "Warning", TelemetrySchema.GetDiagnosticCategory(diag.Code));
        }
    }
}

/// <summary>
/// Options for compilation.
/// </summary>
public sealed class CompilationOptions
{
    public LanguageVersion TargetLanguageVersion { get; init; }
    internal CrossModuleTypeRegistry? CrossModuleTypes { get; set; }

    /// <summary>
    /// Enable verbose output.
    /// </summary>
    public bool Verbose { get; init; }

    /// <summary>
    /// Bare or explicit function target → actual emitted namespace/static-class
    /// container, for cross-module call qualification at emission (G3/#809).
    /// Built by the multi-file driver from a pre-parse of all inputs;
    /// unambiguous targets only. Settable (not init)
    /// because the driver constructs per-file options via a factory and applies
    /// the shared map afterward.
    /// </summary>
    public IReadOnlyDictionary<string, CrossModuleFunctionTarget>? CrossModuleFunctionModules
    {
        get;
        set;
    }

    /// <summary>
    /// Writer for verbose/status messages emitted during compilation phases.
    /// Null (the default) means standard output. Structured output modes
    /// (<c>--format json|sarif</c>) redirect this to standard error so stdout
    /// stays reserved for the machine-readable diagnostic document.
    /// </summary>
    public TextWriter? StatusWriter { get; init; }

    /// <summary>
    /// Enable strict API mode: requires explicit breaking-change metadata for public API changes.
    /// </summary>
    public bool StrictApi { get; init; }

    /// <summary>
    /// Require documentation on public functions and types.
    /// </summary>
    public bool RequireDocs { get; init; }

    /// <summary>
    /// Enable effect enforcement checking.
    /// Enabled by default; tests and analysis passes rely on this.
    /// </summary>
    public bool EnforceEffects { get; init; } = true;

    /// <summary>
    /// #1802: when set, the effect pass records how much of the module is outside effect
    /// checking because of <c>unknown</c>; read it from <see cref="UnknownEffectRecorder.Record"/>.
    /// Off by default. Recording does not change diagnostics or generated code.
    /// </summary>
    public UnknownEffectRecorder? UnknownEffects { get; init; }

    /// <summary>
    /// Policy for handling unknown external calls.
    /// </summary>
    public UnknownCallPolicy UnknownCallPolicy { get; init; } = UnknownCallPolicy.Strict;

    /// <summary>
    /// Promote unknown external call warnings (Calor0411) to errors.
    /// </summary>
    public bool StrictEffects { get; init; }

    /// <summary>
    /// Contract enforcement mode.
    /// </summary>
    public ContractMode ContractMode { get; init; } = ContractMode.Debug;

    /// <summary>
    /// Project directory for loading .calor-effects.json manifests.
    /// </summary>
    public string? ProjectDirectory { get; init; }

    /// <summary>
    /// Enable compile-time IL analysis of referenced assemblies to resolve
    /// effects for methods not covered by manifests. Default: false (opt-in).
    /// </summary>
    public bool EnableILAnalysis { get; init; }

    /// <summary>
    /// Paths to referenced assemblies for cross-assembly IL analysis.
    /// Populated from MSBuild @(ReferencePath) items.
    /// </summary>
    public IReadOnlyList<string>? ReferencedAssemblyPaths { get; init; }

    /// <summary>
    /// The preprocessor symbols the generated C# is built with (MSBuild
    /// <c>DefineConstants</c> for one target framework). When set, the effect pass binds
    /// source calls in that one configuration. Null (the default) binds every
    /// configuration of the condition symbols, up to eight, and fails effect checking
    /// beyond that.
    /// </summary>
    public IReadOnlyList<string>? PreprocessorSymbols { get; init; }

    /// <summary>
    /// Whether generated C# validation accepts unsafe code. Standalone compilation
    /// defaults to true; project surfaces override this with the project's setting.
    /// </summary>
    public bool AllowUnsafeCode { get; init; } = true;

    /// <summary>
    /// Import System during generated-C# validation. Low-level callers default to
    /// standalone; project-facing commands explicitly enable this context.
    /// </summary>
    public bool IncludeImplicitSystemUsing { get; init; }

    /// <summary>
    /// The project's <c>Nullable</c> setting (#1782). A whole-file preserved original is
    /// compiled in this context, and generated-C# validation uses it. Low-level callers
    /// default to disable, the context Roslyn gives a generated file.
    /// </summary>
    public Microsoft.CodeAnalysis.NullableContextOptions ProjectNullableContext { get; init; }

    /// <summary>
    /// Explicitly emit C# without Roslyn validation. This mode is unsafe and must
    /// never be reported as a validated compilation success.
    /// </summary>
    public bool UnsafeTranspileOnly { get; set; }

    /// <summary>
    /// Multi-file orchestration defers validation until every generated tree is
    /// available for one project-aware Roslyn compilation.
    /// </summary>
    public bool DeferGeneratedOutputValidation { get; set; }

    /// <summary>
    /// Shared compilation context for reusing expensive state across file compilations.
    /// Holds the shared EffectResolver with IL analyzer attached.
    /// </summary>
    public CompilationContext? Context { get; init; }

    /// <summary>
    /// Enable static contract verification with Z3 SMT solver.
    /// </summary>
    public bool VerifyContracts { get; init; }

    /// <summary>
    /// Delete runtime contract guards on a clean Proven verdict. Default <c>true</c>
    /// since v0.15 (roadmap §4.5): the re-enable condition registered in v0.13 §2.1 —
    /// the verifier/runtime differential suite at 0 mismatches over the pinned
    /// modeled-forms denominator (coverage 40/65) — is met. Set <c>false</c>
    /// (CLI <c>--keep-proven-guards</c>, MSBuild <c>CalorElideProvenGuards=false</c>)
    /// to keep every guard: the verdict is then reported, never acted on. Vacuous
    /// proofs, Assumed/Timeout/Refuted verdicts and preconditions never elide.
    /// This default must stay equal across CLI, <see cref="CompilationOptions"/>,
    /// the MSBuild task and Sdk.targets (pinned by
    /// <c>EffectDefaultEquivalenceTests</c>).
    /// </summary>
    public bool ElideProvenGuards { get; init; } = true;

    /// <summary>
    /// Options for verification result caching.
    /// </summary>
    public VerificationCacheOptions? VerificationCacheOptions { get; init; }

    /// <summary>
    /// Z3 solver timeout per contract in milliseconds.
    /// Default: 5000ms (5 seconds).
    /// </summary>
    public uint VerificationTimeoutMs { get; init; } = VerificationOptions.DefaultTimeoutMs;

    /// <summary>
    /// Verification results populated after running verification pass.
    /// </summary>
    public ModuleVerificationResult? VerificationResults { get; internal set; }

    /// <summary>
    /// Enable advanced verification analyses (dataflow, bug patterns, taint tracking).
    /// </summary>
    public bool EnableVerificationAnalyses { get; init; }

    /// <summary>
    /// Options for verification analyses.
    /// </summary>
    public Analysis.VerificationAnalysisOptions? VerificationAnalysisOptions { get; init; }

    /// <summary>
    /// Results from verification analyses.
    /// </summary>
    public Analysis.VerificationAnalysisResult? VerificationAnalysisResult { get; internal set; }

    /// <summary>
    /// Enable the type checking phase. Default-on since v0.12 (PP-A1 item 9).
    /// </summary>
    /// <remarks>
    /// The default is <see cref="TypeCheckingDefault"/>, which is <c>true</c> unless
    /// <c>CALOR_NO_TYPE_CHECK=1</c> is set. The opt-out is read <em>here</em>, at the default,
    /// rather than threaded through the ~30 sites that construct <see cref="CompilationOptions"/>:
    /// a default flip that can reject a previously-compiling program needs an escape hatch on
    /// every entry point — <c>run</c>, <c>test</c>, <c>watch</c>, <c>verify</c>, the MCP tools and
    /// the MSBuild task inside the published SDK — and hand-threading a flag would have covered
    /// <c>build</c> only. The CLI flag <c>--no-type-check</c> and the MSBuild property
    /// <c>CalorTypeCheck</c> set this explicitly; the variable is the backstop that cannot be
    /// forgotten at a new construction site.
    /// </remarks>
    public bool EnableTypeChecking { get; init; } = TypeCheckingDefault;

    /// <summary>
    /// The type-checking default, honouring <c>CALOR_NO_TYPE_CHECK</c>. Explicit setters should
    /// AND against this rather than assigning <c>true</c>, so an explicit "on" from a default-on
    /// CLI flag does not silently defeat the environment opt-out.
    /// </summary>
    public static bool TypeCheckingDefault
    {
        get
        {
            var v = Environment.GetEnvironmentVariable("CALOR_NO_TYPE_CHECK");
            return v is not ("1" or "true" or "TRUE" or "True");
        }
    }

    /// <summary>
    /// Enable strict bind-inference diagnostics (Calor0251-0253). Default-on
    /// since v0.6.3 (RFC v0.6 bind-inference-formalization §6). When false,
    /// only Calor0250 (BindRequiresTypeOrInitializer) is enforced. Opt-out
    /// via the CLI flag <c>--no-strict-bind-inference</c>.
    /// </summary>
    public bool StrictBindInference { get; init; } = true;

    /// <summary>
    /// Cancellation token for aborting long-running operations (e.g., Z3 verification).
    /// Checked between compilation phases and between individual contract verifications.
    /// </summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// Enable refinement type verification (obligation generation + Z3 solving).
    /// </summary>
    public bool VerifyRefinements { get; init; }

    /// <summary>
    /// Obligation tracker populated after running obligation verification.
    /// </summary>
    public Verification.Obligations.ObligationTracker? ObligationResults { get; internal set; }

    /// <summary>
    /// Policy controlling how obligation statuses map to compiler behavior.
    /// Default: failed=Error, boundary=AlwaysGuard, timeout=WarnAndGuard.
    /// </summary>
    public Verification.Obligations.ObligationPolicy ObligationPolicy { get; init; } = Verification.Obligations.ObligationPolicy.Default;

    /// <summary>
    /// Emit <c>#line</c> directives in generated C# mapping each statement back
    /// to its <c>.calr</c> source location, so Roslyn diagnostics and runtime
    /// stack traces point at the Calor source instead of the generated file.
    /// Default: true. Requires a source file path to be passed to
    /// <see cref="Program.Compile(string, string?, CompilationOptions)"/>;
    /// with a null path no directives are emitted.
    /// </summary>
    public bool EmitLineDirectives { get; init; } = true;

    /// <summary>
    /// Experimental feature flags. Used by Phase 0+ of the Calor-native type-system
    /// research plan (<c>docs/plans/calor-native-type-system-v2.md</c>). Each hypothesis
    /// lands behind a named flag; features check <c>ExperimentalFlags.IsEnabled(name)</c>
    /// before acting.
    /// </summary>
    public ExperimentalFlags ExperimentalFlags { get; init; } = ExperimentalFlags.None;
}

/// <summary>
/// Contract enforcement mode.
/// </summary>
public enum ContractMode
{
    /// <summary>
    /// No contract checks emitted.
    /// </summary>
    Off,

    /// <summary>
    /// Full contract checks with detailed messages.
    /// </summary>
    Debug,

    /// <summary>
    /// Lean contract checks with minimal messages.
    /// </summary>
    Release
}

public sealed class CompilationResult
{
    public DiagnosticBag Diagnostics { get; }
    public ModuleNode? Ast { get; }
    public string GeneratedCode { get; }
    public bool HasErrors => Diagnostics.HasErrors;

    public CompilationResult(DiagnosticBag diagnostics, ModuleNode? ast, string generatedCode)
    {
        Diagnostics = diagnostics;
        Ast = ast;
        GeneratedCode = generatedCode;
    }
}
