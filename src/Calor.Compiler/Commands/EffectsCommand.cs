using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Effects.Manifests;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Commands;

/// <summary>
/// CLI commands for working with effect manifests and resolving effects.
/// </summary>
public static class EffectsCommand
{
    public static Command Create()
    {
        var command = new Command("effects", "Work with effect declarations and manifests");

        command.Subcommands.Add(CreateResolveCommand());
        command.Subcommands.Add(CreateValidateCommand());
        command.Subcommands.Add(CreateListCommand());
        command.Subcommands.Add(CreateSuggestCommand());

        return command;
    }

    private static Command CreateResolveCommand()
    {
        var signatureArgument = new Argument<string>("signature")
        {
            Description = "Method signature to resolve (e.g., 'System.Console.WriteLine' or 'File.ReadAllText')"
        };

        var projectOption = new Option<DirectoryInfo?>("--project", "-p")
        {
            Description = "Project directory for loading project-local manifests"
        };

        var solutionOption = new Option<DirectoryInfo?>("--solution", "-s")
        {
            Description = "Solution directory for loading solution-level manifests"
        };

        var jsonOption = new Option<bool>("--json")
        {
            Description = "Output in JSON format"
        };

        var command = new Command("resolve", "Resolve effects for a method signature")
        {
            signatureArgument,
            projectOption,
            solutionOption,
            jsonOption
        };

        // Exit code returned from the action: a code parked only on
        // Environment.ExitCode is overwritten by Main's InvokeAsync return.
        command.SetAction(parseResult =>
        {
            return ExecuteResolve(
                parseResult.GetValue(signatureArgument)!,
                parseResult.GetValue(projectOption),
                parseResult.GetValue(solutionOption),
                parseResult.GetValue(jsonOption));
        });

        return command;
    }

    private static Command CreateValidateCommand()
    {
        var projectOption = new Option<DirectoryInfo?>("--project", "-p")
        {
            Description = "Project directory for loading project-local manifests"
        };

        var solutionOption = new Option<DirectoryInfo?>("--solution", "-s")
        {
            Description = "Solution directory for loading solution-level manifests"
        };

        var command = new Command("validate", "Validate all manifests in search path")
        {
            projectOption,
            solutionOption
        };

        // Exit code returned from the action: a code parked only on
        // Environment.ExitCode is overwritten by Main's InvokeAsync return.
        command.SetAction(parseResult =>
        {
            return ExecuteValidate(
                parseResult.GetValue(projectOption),
                parseResult.GetValue(solutionOption));
        });

        return command;
    }

    private static Command CreateListCommand()
    {
        var projectOption = new Option<DirectoryInfo?>("--project", "-p")
        {
            Description = "Project directory for loading project-local manifests"
        };

        var solutionOption = new Option<DirectoryInfo?>("--solution", "-s")
        {
            Description = "Solution directory for loading solution-level manifests"
        };

        var typeOption = new Option<string?>("--type", "-t")
        {
            Description = "Filter by type name (partial match)"
        };

        var jsonOption = new Option<bool>("--json")
        {
            Description = "Output in JSON format"
        };

        var command = new Command("list", "List all types with effect declarations")
        {
            projectOption,
            solutionOption,
            typeOption,
            jsonOption
        };

        command.SetAction(parseResult => ExecuteList(
            parseResult.GetValue(projectOption),
            parseResult.GetValue(solutionOption),
            parseResult.GetValue(typeOption),
            parseResult.GetValue(jsonOption)));

        return command;
    }

    private static int ExecuteResolve(string signature, DirectoryInfo? project, DirectoryInfo? solution, bool json)
    {
        var (typeName, methodName) = ParseSignature(signature);
        if (string.IsNullOrEmpty(typeName) || string.IsNullOrEmpty(methodName))
        {
            // Envelope mode: stdout carries exactly one document, always —
            // including this early exit (envelope schema v1.1 contract).
            if (json)
            {
                Console.WriteLine(EnvelopeWriter.Serialize("effects", null,
                    [new Diagnostic(
                        DiagnosticCode.CliUsageError,
                        DiagnosticSeverity.Error,
                        $"Could not parse signature '{signature}'. Expected format: Type.Method (e.g., 'Console.WriteLine').",
                        filePath: null,
                        line: 1,
                        column: 1)]));
            }
            Console.Error.WriteLine($"Error: Could not parse signature '{signature}'");
            Console.Error.WriteLine("Expected format: Type.Method (e.g., 'Console.WriteLine' or 'System.IO.File.ReadAllText')");
            return 1;
        }

        var loader = new ManifestLoader();
        var resolver = new EffectResolver(loader);
        resolver.Initialize(project?.FullName, solution?.FullName);

        // v0.15 E1 slice 2c — `calor effects explain <Type.Method>` is given a
        // signature as TEXT on the command line; there is no bound receiver to
        // key on, and the ledger counts it honestly as a string fallback.
        var resolution = resolver.Resolve(
            EffectResolverKey.FromStrings(typeName, methodName));

        if (json)
        {
            var output = new
            {
                signature = $"{typeName}.{methodName}",
                status = resolution.Status.ToString(),
                effects = resolution.Effects.IsUnknown
                    ? new[] { "unknown" }
                    : resolution.Effects.Effects.Select(e => EffectSetExtensions.ToSurfaceCode(e.Kind, e.Value)).ToArray(),
                source = resolution.Source
            };
            Console.WriteLine(EnvelopeWriter.Serialize("effects", output));
        }
        else
        {
            Console.WriteLine($"Signature: {typeName}.{methodName}");
            Console.WriteLine($"Status:    {resolution.Status}");
            Console.WriteLine($"Effects:   {resolution.Effects.ToDisplayString()}");
            Console.WriteLine($"Source:    {resolution.Source}");
        }

        // Report any load errors
        if (loader.LoadErrors.Count > 0)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Manifest load errors:");
            foreach (var error in loader.LoadErrors)
            {
                Console.Error.WriteLine($"  - {error}");
            }
        }

        return 0;
    }

    private static int ExecuteValidate(DirectoryInfo? project, DirectoryInfo? solution)
    {
        var loader = new ManifestLoader();
        loader.LoadAll(project?.FullName, solution?.FullName);

        Console.WriteLine($"Loaded {loader.LoadedManifests.Count} manifest(s):");
        foreach (var (manifest, source) in loader.LoadedManifests)
        {
            Console.WriteLine($"  - {source} ({manifest.Mappings.Count} type mappings)");
        }

        var errors = loader.ValidateManifests();

        if (loader.LoadErrors.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Load errors:");
            foreach (var error in loader.LoadErrors)
            {
                Console.WriteLine($"  [ERROR] {error}");
            }
        }

        if (errors.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Validation errors:");
            foreach (var error in errors)
            {
                Console.WriteLine($"  [ERROR] {error}");
            }
            return 1;
        }

        if (loader.LoadErrors.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("All manifests are valid.");
        }

        return 0;
    }

    private static void ExecuteList(DirectoryInfo? project, DirectoryInfo? solution, string? typeFilter, bool json)
    {
        var loader = new ManifestLoader();
        loader.LoadAll(project?.FullName, solution?.FullName);

        var types = new List<TypeListEntry>();

        foreach (var (manifest, source) in loader.LoadedManifests)
        {
            foreach (var mapping in manifest.Mappings)
            {
                if (!string.IsNullOrEmpty(typeFilter) &&
                    !mapping.Type.Contains(typeFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var methodCount = (mapping.Methods?.Count ?? 0) +
                                  (mapping.Getters?.Count ?? 0) +
                                  (mapping.Setters?.Count ?? 0) +
                                  (mapping.Fields?.Count ?? 0) +
                                  (mapping.Constructors?.Count ?? 0);

                types.Add(new TypeListEntry(
                    mapping.Type,
                    source.FilePath,
                    mapping.DefaultEffects ?? new List<string>(),
                    methodCount
                ));
            }
        }

        types = types.OrderBy(t => t.Type).ToList();

        if (json)
        {
            var output = types.Select(t => new
            {
                type = t.Type,
                source = t.Source,
                defaultEffects = t.DefaultEffects,
                methodCount = t.MethodCount
            });
            Console.WriteLine(EnvelopeWriter.Serialize("effects", output));
        }
        else
        {
            Console.WriteLine($"Types with effect declarations ({types.Count}):");
            Console.WriteLine();

            foreach (var entry in types)
            {
                var defaultStr = entry.DefaultEffects.Count > 0
                    ? $" (default: {string.Join(", ", entry.DefaultEffects)})"
                    : entry.DefaultEffects.Count == 0 && entry.MethodCount == 0 ? " (pure)" : "";
                Console.WriteLine($"  {entry.Type}{defaultStr}");
                Console.WriteLine($"    Source: {entry.Source}");
                if (entry.MethodCount > 0)
                {
                    Console.WriteLine($"    Methods: {entry.MethodCount}");
                }
            }
        }
    }

    private static (string TypeName, string MethodName) ParseSignature(string signature)
    {
        // Handle patterns like "Console.WriteLine", "File.ReadAllText", "System.IO.File.ReadAllText"
        var lastDot = signature.LastIndexOf('.');
        if (lastDot <= 0)
            return ("", "");

        var methodName = signature[(lastDot + 1)..];
        var typePart = signature[..lastDot];

        // If type part doesn't contain a dot, try common namespaces
        if (!typePart.Contains('.'))
        {
            // Map common short names to full types
            typePart = EffectEnforcementPass.MapShortTypeNameToFullName(typePart);
        }

        return (typePart, methodName);
    }

    private sealed record TypeListEntry(string Type, string Source, List<string> DefaultEffects, int MethodCount);

    // ========================================================================
    // effects suggest
    // ========================================================================

    private static Command CreateSuggestCommand()
    {
        var inputOption = new Option<FileInfo[]>("--input", "-i")
        {
            Description = "Calor source file(s) to analyze",
            Required = true,
            Arity = ArgumentArity.OneOrMore
        };

        var projectOption = new Option<DirectoryInfo?>("--project", "-p")
        {
            Description = "Project directory for manifest loading context"
        };

        var solutionOption = new Option<DirectoryInfo?>("--solution", "-s")
        {
            Description = "Solution directory for manifest loading context"
        };

        var outputOption = new Option<FileInfo?>("--output", "-o")
        {
            Description = "Output file path (default: .calor-effects.suggested.json)"
        };

        var mergeOption = new Option<bool>("--merge")
        {
            Description = "Merge into existing .calor-effects.json instead of writing a separate file",
            DefaultValueFactory = _ => false
        };

        var jsonOption = new Option<bool>("--json")
        {
            Description = "Output JSON to stdout",
            DefaultValueFactory = _ => false
        };

        var command = new Command("suggest", "Generate a manifest template for unresolved external calls")
        {
            inputOption, projectOption, solutionOption, outputOption, mergeOption, jsonOption
        };

        // Exit code returned from the action: a code parked only on
        // Environment.ExitCode is overwritten by Main's InvokeAsync return.
        command.SetAction(parseResult =>
        {
            return ExecuteSuggest(
                parseResult.GetValue(inputOption) ?? [],
                parseResult.GetValue(projectOption),
                parseResult.GetValue(solutionOption),
                parseResult.GetValue(outputOption),
                parseResult.GetValue(mergeOption),
                parseResult.GetValue(jsonOption));
        });

        return command;
    }

    /// <summary>
    /// Envelope mode (--json): stdout carries exactly one document, always —
    /// including early-exit error paths, which get a CLI-band diagnostic.
    /// </summary>
    private static void EmitSuggestErrorEnvelope(string code, string message, string? filePath)
    {
        Console.WriteLine(EnvelopeWriter.Serialize("effects", null,
            [new Diagnostic(code, DiagnosticSeverity.Error, message, filePath, line: 1, column: 1)]));
    }

    private static int ExecuteSuggest(
        FileInfo[] inputFiles,
        DirectoryInfo? project,
        DirectoryInfo? solution,
        FileInfo? output,
        bool merge,
        bool json)
    {
        if (merge && json)
        {
            EmitSuggestErrorEnvelope(DiagnosticCode.CliUsageError,
                "--merge and --json are mutually exclusive.", filePath: null);
            Console.Error.WriteLine("Error: --merge and --json are mutually exclusive.");
            return 2;
        }

        // Step 1+2: Parse each file and build combined function maps
        var allModules = new List<ModuleNode>();
        var combinedFunctionNames = new HashSet<string>(StringComparer.Ordinal);
        var combinedMethodNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var inputFile in inputFiles)
        {
            if (!inputFile.Exists)
            {
                if (json)
                {
                    EmitSuggestErrorEnvelope(DiagnosticCode.CliInputNotFound,
                        $"File not found: {inputFile.FullName}", inputFile.FullName);
                }
                Console.Error.WriteLine($"Error: File not found: {inputFile.FullName}");
                return 1;
            }

            var source = File.ReadAllText(inputFile.FullName);
            var diagnostics = new DiagnosticBag();
            diagnostics.SetFilePath(inputFile.FullName);

            var lexer = new Lexer(source, diagnostics);
            var tokens = lexer.TokenizeAllForParser();
            if (diagnostics.HasErrors)
            {
                if (json)
                {
                    // The real lexer diagnostics (with their own codes) flow
                    // into the envelope directly.
                    Console.WriteLine(EnvelopeWriter.Serialize("effects", null, diagnostics.Errors));
                }
                Console.Error.WriteLine($"Error: Failed to lex {inputFile.Name}:");
                foreach (var diag in diagnostics.Errors)
                    Console.Error.WriteLine($"  {diag.Message}");
                return 1;
            }

            var parser = new Parser(tokens, diagnostics);
            var module = parser.Parse();
            if (diagnostics.HasErrors)
            {
                if (json)
                {
                    Console.WriteLine(EnvelopeWriter.Serialize("effects", null, diagnostics.Errors));
                }
                Console.Error.WriteLine($"Error: Failed to parse {inputFile.Name}:");
                foreach (var diag in diagnostics.Errors)
                    Console.Error.WriteLine($"  {diag.Message}");
                return 1;
            }

            allModules.Add(module);

            // Build internal function map for this module
            var callGraph = CallGraphAnalysis.Build(module);
            foreach (var name in callGraph.FunctionNameToId.Keys)
                combinedFunctionNames.Add(name);
            foreach (var name in callGraph.MethodNameToIds.Keys)
                combinedMethodNames.Add(name);
        }

        // Step 3: Collect all external calls from all modules
        var allCalls = new List<CollectedCall>();
        foreach (var module in allModules)
        {
            allCalls.AddRange(ExternalCallCollector.Collect(module));
        }

        // Step 4: Filter internal calls, then resolve against manifests
        var loader = new ManifestLoader();
        var resolver = new EffectResolver(loader);
        resolver.Initialize(project?.FullName, solution?.FullName);

        var unresolvedCalls = allCalls
            .Where(call => !IsInternalCall(call, combinedFunctionNames, combinedMethodNames))
            .Where(call =>
            {
                // v0.15 E1 slice 2c — `calor effects suggest` works from
                // CollectedCall, which is (text, text, kind). String fallback,
                // and the key ledger says so.
                if (call.Kind == CallKind.Constructor)
                {
                    return resolver.Resolve(EffectResolverKey.FromStrings(
                        call.TypeName, ".ctor", kind: EffectMemberKind.Constructor))
                        .Status == EffectResolutionStatus.Unknown;
                }

                return resolver.Resolve(
                    EffectResolverKey.FromStrings(call.TypeName, call.MethodName))
                    .Status == EffectResolutionStatus.Unknown;
            })
            .Distinct()
            .ToList();

        // v0.15 E1: a call whose receiver the binder could not vouch for
        // carries the receiver's source text, not a type. It is reported as a
        // Calor1360 warning (stderr in text mode; `diagnostics` in the JSON
        // envelope) and never turned into a manifest entry keyed on that text.
        var untypedReceiverCalls = unresolvedCalls
            .Where(call => !call.ReceiverResolved)
            .ToList();
        unresolvedCalls = unresolvedCalls
            .Where(call => call.ReceiverResolved)
            .ToList();
        var receiverDiagnostics = new DiagnosticBag();
        foreach (var call in untypedReceiverCalls.OrderBy(c => c.TypeName).ThenBy(c => c.MethodName))
        {
            var message =
                $"Receiver '{call.TypeName}' of call '{call.TypeName}.{call.MethodName}' has no resolved type: " +
                "it may be a variable whose type could not be inferred, a member chain, a function value, " +
                "or a plain object. The call is unresolved and was not added to the manifest; " +
                "give the binding an explicit type (or call through the declaring type) so its effects can be looked up.";
            receiverDiagnostics.ReportWarning(TextSpan.Empty, DiagnosticCode.EffectsSuggestUntypedReceiver, message);
            Console.Error.WriteLine($"warning {DiagnosticCode.EffectsSuggestUntypedReceiver}: {message}");
        }

        // Handle "all resolved" case
        if (unresolvedCalls.Count == 0)
        {
            if (!json)
            {
                Console.WriteLine(untypedReceiverCalls.Count == 0
                    ? "All external calls are resolved. No supplemental manifest needed."
                    : "All typed external calls are resolved. No supplemental manifest needed " +
                      $"({untypedReceiverCalls.Count} call{(untypedReceiverCalls.Count != 1 ? "s" : "")} " +
                      "on receivers with no resolved type — see warnings above).");
            }
            else
            {
                Console.WriteLine(EnvelopeWriter.Serialize(
                    "effects",
                    new
                    {
                        unresolved = 0,
                        types = Array.Empty<object>(),
                        untypedReceivers = untypedReceiverCalls.Count,
                    },
                    receiverDiagnostics));
            }
            return 0;
        }

        // Step 5: Build manifest
        var manifest = BuildSuggestedManifest(unresolvedCalls, inputFiles);

        // Output
        var jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        var manifestJson = JsonSerializer.Serialize(manifest, jsonOptions);

        if (json)
        {
            // Stdout is command output → envelope; the manifest file itself
            // (written below in non-json mode) stays raw. The manifest keeps
            // its shape at the root of `data`; `untypedReceivers` is added
            // beside it so the count is present on both suggest paths.
            var payload = JsonNode.Parse(manifestJson)!.AsObject();
            payload["untypedReceivers"] = untypedReceiverCalls.Count;
            Console.WriteLine(EnvelopeWriter.SerializeRaw("effects", payload.ToJsonString(), receiverDiagnostics));
            return 0;
        }

        // Console summary
        var fileNames = string.Join(", ", inputFiles.Select(f => f.Name));
        Console.WriteLine($"Analyzing {fileNames}...");

        var groupedByType = unresolvedCalls
            .GroupBy(c => c.TypeName)
            .OrderBy(g => g.Key);

        var totalMethods = unresolvedCalls.Count;
        var totalTypes = groupedByType.Count();
        Console.WriteLine($"Found {totalMethods} unresolved external call{(totalMethods != 1 ? "s" : "")} across {totalTypes} type{(totalTypes != 1 ? "s" : "")}:");
        if (untypedReceiverCalls.Count > 0)
        {
            Console.WriteLine(
                $"  (+{untypedReceiverCalls.Count} call{(untypedReceiverCalls.Count != 1 ? "s" : "")} " +
                "on receivers with no resolved type — see warnings above; not in the manifest)");
        }
        Console.WriteLine();

        foreach (var group in groupedByType)
        {
            var typeName = group.Key;
            var isLikelyVariable = !typeName.Contains('.') &&
                typeName.Length > 0 && char.IsLower(typeName[0]) &&
                EffectEnforcementPass.MapShortTypeNameToFullName(typeName) == typeName;

            if (isLikelyVariable)
                Console.WriteLine($"  {typeName}  (⚠ likely a variable name — replace with the actual type)");
            else
                Console.WriteLine($"  {typeName}");

            foreach (var call in group.OrderBy(c => c.MethodName))
            {
                var kindLabel = call.Kind switch
                {
                    CallKind.Constructor => " [ctor]",
                    CallKind.Getter => " [get]",
                    CallKind.Setter => " [set]",
                    _ => ""
                };
                Console.WriteLine($"    {call.MethodName,-30} → [\"{UnfilledEffectCode}\"]{kindLabel}");
            }
            Console.WriteLine();
        }

        // Write file
        var outputPath = output?.FullName;
        if (merge)
        {
            outputPath ??= Path.Combine(project?.FullName ?? ".", ".calor-effects.json");
            if (File.Exists(outputPath))
            {
                try
                {
                    manifest = MergeManifest(outputPath, manifest);
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Error: cannot read existing manifest {outputPath}: {ex.Message}");
                    Console.Error.WriteLine("The file was not changed. Fix it, or pass -o to write the suggestions elsewhere.");
                    return 2;
                }
                manifestJson = JsonSerializer.Serialize(manifest, jsonOptions);
            }
        }
        else
        {
            outputPath ??= Path.Combine(project?.FullName ?? ".", ".calor-effects.suggested.json");
        }

        try
        {
            File.WriteAllText(outputPath, manifestJson);
            Console.WriteLine($"Written to {outputPath}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error writing file: {ex.Message}");
            return 2;
        }

        Console.WriteLine();
        Console.WriteLine($"Every entry was written as [\"{UnfilledEffectCode}\"]: callers are still charged the unknown effect,");
        Console.WriteLine("so a pure caller still reports Calor0410 until you replace the entry with the member's real effects.");
        Console.WriteLine("Hint: Common effects are cw (console), fs:r/fs:w (file), db:r/db:w (database),");
        Console.WriteLine("      net:r/net:w (network), mut (mutation), rand (random), time (system time).");
        Console.WriteLine("      [] claims the member is pure. Write it only after reading the member's code.");
        return 0;
    }

    private static bool IsInternalCall(
        CollectedCall call,
        HashSet<string> functionNames,
        HashSet<string> methodNames)
    {
        // For constructor calls, the type name itself isn't a function
        if (call.Kind == CallKind.Constructor)
            return false;

        // Check if the method name matches an internal function
        if (functionNames.Contains(call.MethodName))
            return true;

        // For dotted targets, check bare method name against class methods
        if (methodNames.Contains(call.MethodName))
            return true;

        // Check the full "Type.Method" as a function name (some modules use dotted names)
        var fullTarget = $"{call.TypeName}.{call.MethodName}";
        if (functionNames.Contains(fullTarget))
            return true;

        return false;
    }

    /// <summary>
    /// Effect code written for every entry <c>suggest</c> produces. An empty list
    /// would be an explicit purity claim nobody has made; <c>unknown</c> resolves the
    /// call while still charging callers the unknown effect (#1814).
    /// </summary>
    internal const string UnfilledEffectCode = "unknown";

    private static List<string> UnfilledEffects() => new() { UnfilledEffectCode };

    internal static EffectManifest BuildSuggestedManifest(
        List<CollectedCall> unresolvedCalls,
        FileInfo[] inputFiles)
    {
        var fileNames = string.Join(", ", inputFiles.Select(f => f.Name));

        var manifest = new EffectManifest
        {
            Version = "1.0",
            Description = $"Suggested effects for unresolved calls in {fileNames}",
            Confidence = "inferred",
            GeneratedBy = "calor effects suggest",
            GeneratedAt = DateTime.UtcNow.ToString("O")
        };

        var grouped = unresolvedCalls
            .GroupBy(c => c.TypeName)
            .OrderBy(g => g.Key);

        foreach (var group in grouped)
        {
            var mapping = new TypeMapping { Type = group.Key };

            foreach (var call in group.OrderBy(c => c.MethodName).DistinctBy(c => (c.MethodName, c.Kind)))
            {
                switch (call.Kind)
                {
                    case CallKind.Constructor:
                        mapping.Constructors ??= new Dictionary<string, List<string>>();
                        mapping.Constructors["()"] = UnfilledEffects();
                        break;
                    case CallKind.Getter:
                        mapping.Getters ??= new Dictionary<string, List<string>>();
                        mapping.Getters[call.MethodName] = UnfilledEffects();
                        break;
                    case CallKind.Setter:
                        mapping.Setters ??= new Dictionary<string, List<string>>();
                        mapping.Setters[call.MethodName] = UnfilledEffects();
                        break;
                    default:
                        mapping.Methods ??= new Dictionary<string, List<string>>();
                        mapping.Methods[call.MethodName] = UnfilledEffects();
                        break;
                }
            }

            manifest.Mappings.Add(mapping);
        }

        return manifest;
    }

    /// <summary>
    /// Adds the suggested types and members to the manifest at <paramref name="existingPath"/>
    /// without overwriting any existing entry. Throws when that file cannot be read or
    /// parsed, so the caller can leave it untouched.
    /// </summary>
    internal static EffectManifest MergeManifest(string existingPath, EffectManifest suggested)
    {
        var existingJson = File.ReadAllText(existingPath);
        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
        var existing = JsonSerializer.Deserialize<EffectManifest>(existingJson, jsonOptions)
            ?? throw new InvalidDataException("the manifest is JSON null, not an object.");
        existing.Mappings ??= new List<TypeMapping>();

        // Preserve existing metadata
        suggested.Version = existing.Version;
        suggested.Description = existing.Description;
        suggested.Confidence = existing.Confidence;
        suggested.GeneratedBy = existing.GeneratedBy;
        suggested.GeneratedAt = existing.GeneratedAt;
        suggested.Library = existing.Library;
        suggested.LibraryVersion = existing.LibraryVersion;
        suggested.NamespaceDefaults = existing.NamespaceDefaults;

        // Merge mappings: add new types/methods, preserve existing
        var existingTypes = new Dictionary<string, TypeMapping>(StringComparer.Ordinal);
        foreach (var mapping in existing.Mappings)
            existingTypes.TryAdd(mapping.Type, mapping);

        foreach (var suggestedMapping in suggested.Mappings)
        {
            if (existingTypes.TryGetValue(suggestedMapping.Type, out var existingMapping))
            {
                // Type exists — merge methods
                MergeDictionary(existingMapping.Methods, suggestedMapping.Methods);
                MergeDictionary(existingMapping.Getters, suggestedMapping.Getters);
                MergeDictionary(existingMapping.Setters, suggestedMapping.Setters);
                MergeDictionary(existingMapping.Constructors, suggestedMapping.Constructors);
            }
            else
            {
                // New type — add it
                existing.Mappings.Add(suggestedMapping);
            }
        }

        return existing;
    }

    internal static void MergeDictionary(
        Dictionary<string, List<string>>? existing,
        Dictionary<string, List<string>>? suggested)
    {
        if (suggested == null) return;
        if (existing == null) return;

        foreach (var (key, value) in suggested)
        {
            // Only add if the key doesn't exist (never overwrite existing entries)
            existing.TryAdd(key, value);
        }
    }
}
