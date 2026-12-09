using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Ids;
using Calor.Compiler.Init;
using Calor.Compiler.Parsing;
using Calor.Compiler.Telemetry;

namespace Calor.Compiler.Commands;

/// <summary>
/// CLI command for AI agent hook integration.
/// Validates tool inputs to enforce Calor-first development.
/// Supports both Claude Code (exit codes) and Gemini CLI (JSON output) formats.
/// </summary>
public static class HookCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions JsonOutputOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static Command Create()
    {
        var command = new Command("hook", "AI agent hook commands for Calor-first enforcement");

        command.Subcommands.Add(CreateValidateWriteCommand());
        command.Subcommands.Add(CreateValidateEditCommand());
        command.Subcommands.Add(CreateValidateCalrContentCommand());
        command.Subcommands.Add(CreatePostWriteLintCommand());
        command.Subcommands.Add(CreateValidateIdsCommand());
        command.Subcommands.Add(CreateCodexWriteHookCommand());

        return command;
    }

    private static Command CreateCodexWriteHookCommand()
    {
        var phaseOption = new Option<string>("--phase") { Description = "Hook phase: pre or post", DefaultValueFactory = _ => "pre" };
        var command = new Command("codex-write", "Validate Codex apply_patch writes using the Codex hook stdin schema")
        {
            phaseOption
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var phase = parseResult.GetValue(phaseOption) ?? "pre";
            var envelope = await Console.In.ReadToEndAsync();
            return await RunCodexWriteHookAsync(envelope, phase);
        });

        return command;
    }

    /// <summary>
    /// Adapts Codex's hook envelope (delivered on stdin) to Calor's existing
    /// per-file validators. Codex apply_patch calls carry paths inside the
    /// patch command rather than in Claude's file_path field.
    /// </summary>
    public static async Task<int> RunCodexWriteHookAsync(string envelopeJson, string phase)
        => await RunCodexWriteHookAsync(envelopeJson, phase, input => PostWriteLintAsync(input));

    internal static async Task<int> RunCodexWriteHookAsync(
        string envelopeJson,
        string phase,
        Func<string, Task<int>> postWriteLint)
    {
        var isPost = string.Equals(phase, "post", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(envelopeJson);
            if (!document.RootElement.TryGetProperty("tool_input", out var toolInput) ||
                toolInput.ValueKind != JsonValueKind.Object ||
                !toolInput.TryGetProperty("command", out var commandElement) ||
                commandElement.ValueKind != JsonValueKind.String)
            {
                return ReportCodexSchemaFailure(isPost, "Codex hook input did not contain tool_input.command.");
            }

            var patch = commandElement.GetString();
            if (string.IsNullOrEmpty(patch))
            {
                return ReportCodexSchemaFailure(isPost, "Codex hook input contained an empty apply_patch command.");
            }

            var targets = ExtractApplyPatchTargets(patch);
            if (!targets.HasRecognizedOperation)
            {
                return ReportCodexSchemaFailure(isPost, "Calor could not identify any destination paths in the apply_patch command.");
            }
            var paths = targets.DestinationPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            if (isPost)
            {
                var failed = false;
                foreach (var path in paths.Where(path => path.EndsWith(".calr", StringComparison.OrdinalIgnoreCase)))
                {
                    var input = JsonSerializer.Serialize(new { file_path = path });
                    failed |= await postWriteLint(input) != 0;
                }
                return failed ? 1 : 0;
            }

            foreach (var path in paths)
            {
                var input = JsonSerializer.Serialize(new { file_path = path });
                var (exitCode, reason, _) = ValidateWriteWithReason(input);
                if (exitCode != 0)
                {
                    Console.Error.WriteLine(reason);
                    return 2; // Codex PreToolUse blocking exit code
                }
            }

            return 0;
        }
        catch (JsonException)
        {
            return ReportCodexSchemaFailure(isPost, "Codex hook input was not valid JSON.");
        }
    }

    private static int ReportCodexSchemaFailure(bool isPost, string detail)
    {
        Console.Error.WriteLine($"Calor Codex hook schema mismatch: {detail} Refusing to silently skip validation.");
        return isPost ? 1 : 2;
    }

    private sealed record ApplyPatchTargets(bool HasRecognizedOperation, IReadOnlyList<string> DestinationPaths);

    private static ApplyPatchTargets ExtractApplyPatchTargets(string patch)
    {
        var matches = Regex.Matches(
            patch,
            @"(?m)^\*\*\* (?<kind>Add|Update|Delete) File: (?<path>.+?)\r?$|^\*\*\* Move to: (?<move>.+?)\r?$",
            RegexOptions.CultureInvariant);

        var destinations = new List<string>();
        for (var index = 0; index < matches.Count; index++)
        {
            var match = matches[index];
            if (!match.Groups["kind"].Success || match.Groups["kind"].Value == "Delete")
            {
                continue;
            }

            var destination = match.Groups["path"].Value.Trim();
            if (match.Groups["kind"].Value == "Update" &&
                index + 1 < matches.Count &&
                matches[index + 1].Groups["move"].Success)
            {
                destination = matches[index + 1].Groups["move"].Value.Trim();
                index++;
            }

            destinations.Add(destination);
        }

        return new ApplyPatchTargets(matches.Count > 0, destinations);
    }

    private static Command CreateValidateWriteCommand()
    {
        var inputArgument = new Argument<string>("tool-input")
        {
            Description = "The JSON tool input from the AI agent"
        };

        var formatOption = new Option<string?>("--format", "-f")
        {
            Description = "Output format: 'gemini' for JSON response, default for exit codes only"
        };

        var command = new Command("validate-write", "Validate a Write tool call to enforce Calor-first development")
        {
            inputArgument,
            formatOption
        };

        command.SetAction(parseResult =>
        {
            var toolInputJson = parseResult.GetValue(inputArgument)!;
            var format = parseResult.GetValue(formatOption);
            var isGemini = string.Equals(format, "gemini", StringComparison.OrdinalIgnoreCase);

            var (exitCode, blockReason, suggestedPath) = ValidateWriteWithReason(toolInputJson);

            // Track hook decision in telemetry
            TrackHookDecision("validate-write", toolInputJson, exitCode, isGemini);

            if (isGemini)
            {
                // Gemini CLI expects JSON response via stdout
                OutputGeminiResponse(exitCode, blockReason, suggestedPath);
            }
            else
            {
                // Claude Code uses exit codes and stderr for human-readable output
                if (exitCode != 0 && !string.IsNullOrEmpty(blockReason))
                {
                    Console.Error.WriteLine(blockReason);
                }
            }

            return exitCode;
        });

        return command;
    }

    private static void OutputGeminiResponse(int exitCode, string? blockReason, string? suggestedPath)
    {
        object response;
        if (exitCode == 0)
        {
            response = new GeminiAllowResponse { Decision = "allow" };
        }
        else
        {
            var systemMessage = $"This is a Calor-first project. Create an .calr file instead: {suggestedPath}\n\n" +
                                $"Calor has formal semantics v{SemanticsVersion.VersionString}. Key rules:\n" +
                                "- Overflow traps, evaluation is left-to-right\n" +
                                "- Native source uses the installed compiler's semantics; pin the compiler version\n\n" +
                                $"{TestFilesSentence}\n\n" +
                                "For syntax, use the calor_help tool of the calor MCP server, or the Calor section of GEMINI.md.";
            response = new GeminiDenyResponse
            {
                Decision = "deny",
                Reason = blockReason ?? "Cannot create C# file in Calor-first project",
                SystemMessage = systemMessage
            };
        }

        Console.WriteLine(JsonSerializer.Serialize(response, JsonOutputOptions));
    }

    /// <summary>
    /// Validates a Write tool input and returns exit code.
    /// Returns 0 to allow the operation, 1 to block it.
    /// </summary>
    public static int ValidateWrite(string toolInputJson)
    {
        var (exitCode, _, _) = ValidateWriteWithReason(toolInputJson);
        return exitCode;
    }

    /// <summary>
    /// Validates a Write tool input and returns exit code with reason for blocking.
    /// Returns (0, null, null) to allow, (1, reason, suggestedPath) to block.
    /// </summary>
    public static (int ExitCode, string? BlockReason, string? SuggestedPath) ValidateWriteWithReason(string toolInputJson)
    {
        try
        {
            var input = JsonSerializer.Deserialize<WriteToolInput>(toolInputJson, JsonOptions);

            if (input == null)
            {
                // Can't parse input, allow the operation
                return (0, null, null);
            }

            // Check both snake_case (file_path) and camelCase (filePath)
            var path = input.FilePathSnake ?? input.FilePathCamel;

            if (string.IsNullOrEmpty(path))
            {
                // No file path found, allow the operation
                return (0, null, null);
            }

            // Allow .calr files
            if (path.EndsWith(".calr", StringComparison.OrdinalIgnoreCase))
            {
                return (0, null, null);
            }

            // Allow generated files (.g.cs) anywhere
            if (path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
            {
                return (0, null, null);
            }

            // Allow files in obj/ directory (build artifacts)
            if (path.Contains("/obj/") || path.Contains("\\obj\\") ||
                path.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("obj\\", StringComparison.OrdinalIgnoreCase))
            {
                return (0, null, null);
            }

            // Allow C# test files: any .cs path with a directory segment spelled exactly "tests"
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && IsUnderTestsDirectory(path))
            {
                return (0, null, null);
            }

            // Block new .cs files
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                var suggestedPath = Path.ChangeExtension(path, ".calr");

                var blockReason = $"BLOCKED: Cannot create C# file '{path}'\n\n" +
                                  "This is a Calor-first project. Create an .calr file instead:\n" +
                                  $"  {suggestedPath}\n\n" +
                                  "IMPORTANT: Calor has formal semantics that differ from C#:\n" +
                                  "  - Integer overflow TRAPS (throws OverflowException)\n" +
                                  "  - Evaluation is strictly left-to-right\n" +
                                  $"  - This compiler implements semantics v{SemanticsVersion.VersionString}\n" +
                                  $"  - Pin the compiler version and declare semver \"{SemanticsVersion.VersionString}\" in the module\n\n" +
                                  $"{TestFilesSentence}\n\n" +
                                  "For syntax, use the calor_help tool of the calor MCP server, or the Calor section of your agent file (CLAUDE.md, AGENTS.md or GEMINI.md).";

                return (1, blockReason, suggestedPath);
            }

            // Allow all other file types
            return (0, null, null);
        }
        catch (JsonException)
        {
            // If we can't parse the JSON, allow the operation
            return (0, null, null);
        }
    }

    internal const string TestFilesSentence =
        "C# test files are allowed under tests/ (for example tests/MathTests.cs).";

    /// <summary>
    /// True when a directory segment of <paramref name="path"/> (never the file name) is exactly
    /// <c>tests</c>. The match is ordinal: <c>tests</c> is the only spelling <c>calor check</c>
    /// discovers on a case-sensitive file system.
    /// </summary>
    private static bool IsUnderTestsDirectory(string path)
    {
        var segments = path.Split('/', '\\');
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], "tests", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static Command CreateValidateEditCommand()
    {
        var inputArgument = new Argument<string>("tool-input")
        {
            Description = "The JSON tool input from the AI agent"
        };

        var formatOption = new Option<string?>("--format", "-f")
        {
            Description = "Output format: 'gemini' for JSON response, default for exit codes only"
        };

        var command = new Command("validate-edit", "Validate an Edit tool call to enforce Calor-first development")
        {
            inputArgument,
            formatOption
        };

        command.SetAction(parseResult =>
        {
            var toolInputJson = parseResult.GetValue(inputArgument)!;
            var format = parseResult.GetValue(formatOption);
            var isGemini = string.Equals(format, "gemini", StringComparison.OrdinalIgnoreCase);

            // Edit validation uses the same logic as Write validation
            var (exitCode, blockReason, suggestedPath) = ValidateWriteWithReason(toolInputJson);

            // Track hook decision in telemetry
            TrackHookDecision("validate-edit", toolInputJson, exitCode, isGemini);

            if (isGemini)
            {
                OutputGeminiResponse(exitCode, blockReason, suggestedPath);
            }
            else
            {
                if (exitCode != 0 && !string.IsNullOrEmpty(blockReason))
                {
                    // Adjust message for Edit context
                    var editBlockReason = blockReason.Replace("Cannot create", "Cannot edit");
                    Console.Error.WriteLine(editBlockReason);
                }
            }

            return exitCode;
        });

        return command;
    }

    private static Command CreateValidateCalrContentCommand()
    {
        var inputArgument = new Argument<string>("tool-input")
        {
            Description = "The JSON tool input from the AI agent"
        };

        var command = new Command("validate-calr-content", "Report native .calr syntax diagnostics without blocking the write")
        {
            inputArgument
        };

        command.SetAction(parseResult =>
        {
            var toolInputJson = parseResult.GetValue(inputArgument)!;
            var (exitCode, warning) = ValidateCalrContent(toolInputJson);

            if (!string.IsNullOrEmpty(warning))
            {
                Console.Error.WriteLine(warning);
            }

            return exitCode;
        });

        return command;
    }

    /// <summary>
    /// Checks supplied .calr content with the native parser.
    /// Always allows the write; full compilation remains a separate check.
    /// </summary>
    public static (int ExitCode, string? Warning) ValidateCalrContent(string toolInputJson)
    {
        try
        {
            var input = JsonSerializer.Deserialize<WriteToolInput>(toolInputJson, JsonOptions);

            if (input == null)
            {
                return (0, null);
            }

            var path = input.FilePathSnake ?? input.FilePathCamel;
            var content = input.Content;

            // Only check .calr files
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".calr", StringComparison.OrdinalIgnoreCase))
            {
                return (0, null);
            }

            if (string.IsNullOrEmpty(content))
            {
                return (0, null);
            }

            var diagnostics = new DiagnosticBag();
            var tokens = new Lexer(content, diagnostics).TokenizeAllForParser();
            new Parser(tokens, diagnostics).Parse();
            return (0, diagnostics.HasErrors
                ? "Calor source syntax diagnostics:\n" + string.Join("\n", diagnostics.Errors)
                : null);
        }
        catch (JsonException)
        {
            return (0, null);
        }
    }

    private static Command CreatePostWriteLintCommand()
    {
        var inputArgument = new Argument<string>("tool-input")
        {
            Description = "The JSON tool input from the AI agent"
        };

        var command = new Command("post-write-lint", "Run lint check after .calr file is written")
        {
            inputArgument
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var toolInputJson = parseResult.GetValue(inputArgument)!;
            var exitCode = await PostWriteLintAsync(toolInputJson);
            return exitCode;
        });

        return command;
    }

    /// <summary>
    /// Runs lint check on .calr files after they are written.
    /// Returns 0 if OK or not a .calr file, 1 if lint issues found.
    /// </summary>
    public static async Task<int> PostWriteLintAsync(string toolInputJson)
        => await PostWriteLintAsync(toolInputJson, RunLintProcessAsync);

    internal static async Task<int> PostWriteLintAsync(
        string toolInputJson,
        Func<string, Task<LintProcessResult>> runLint)
    {
        try
        {
            var input = JsonSerializer.Deserialize<WriteToolInput>(toolInputJson, JsonOptions);

            if (input == null)
            {
                return 0;
            }

            var path = input.FilePathSnake ?? input.FilePathCamel;

            // Only lint .calr files
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".calr", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            // Check if file exists
            if (!File.Exists(path))
            {
                return 0;
            }

            try
            {
                var result = await runLint(path);

                if (result.ExitCode != 0)
                {
                    var fileName = Path.GetFileName(path);
                    Console.Error.WriteLine($"Lint issues found in {fileName}:");
                    if (!string.IsNullOrEmpty(result.Output))
                    {
                        Console.Error.WriteLine(result.Output);
                    }
                    if (!string.IsNullOrEmpty(result.Error))
                    {
                        Console.Error.WriteLine(result.Error);
                    }
                    Console.Error.WriteLine($"\nRun 'calor lint --fix {fileName}' to auto-fix.");
                    return 1;
                }

                return 0;
            }
            catch
            {
                // If calor lint fails to run, don't block the operation
                return 0;
            }
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    internal sealed record LintProcessResult(int ExitCode, string Output, string Error);

    private static async Task<LintProcessResult> RunLintProcessAsync(string path)
    {
        var processInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "calor",
            Arguments = $"lint --check \"{path}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = System.Diagnostics.Process.Start(processInfo)
            ?? throw new InvalidOperationException("Could not start calor lint.");
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new LintProcessResult(process.ExitCode, output, error);
    }

    private sealed class WriteToolInput
    {
        [JsonPropertyName("file_path")]
        public string? FilePathSnake { get; set; }

        [JsonPropertyName("filePath")]
        public string? FilePathCamel { get; set; }

        [JsonPropertyName("content")]
        public string? Content { get; set; }
    }

    private sealed class GeminiAllowResponse
    {
        public string Decision { get; set; } = "allow";
    }

    private sealed class GeminiDenyResponse
    {
        public string Decision { get; set; } = "deny";
        public string? Reason { get; set; }
        public string? SystemMessage { get; set; }
    }

    private static Command CreateValidateIdsCommand()
    {
        var inputArgument = new Argument<string>("tool-input")
        {
            Description = "The JSON tool input from the AI agent"
        };

        var formatOption = new Option<string?>("--format", "-f")
        {
            Description = "Output format: 'gemini' for JSON response, default for exit codes only"
        };

        var command = new Command("validate-ids", "Validate IDs in .calr file content")
        {
            inputArgument,
            formatOption
        };

        command.SetAction(parseResult =>
        {
            var toolInputJson = parseResult.GetValue(inputArgument)!;
            var format = parseResult.GetValue(formatOption);

            var (exitCode, blockReason) = ValidateIds(toolInputJson);

            if (string.Equals(format, "gemini", StringComparison.OrdinalIgnoreCase))
            {
                OutputGeminiIdResponse(exitCode, blockReason);
            }
            else
            {
                if (exitCode != 0 && !string.IsNullOrEmpty(blockReason))
                {
                    Console.Error.WriteLine(blockReason);
                }
            }

            return exitCode;
        });

        return command;
    }

    private static void OutputGeminiIdResponse(int exitCode, string? blockReason)
    {
        object response;
        if (exitCode == 0)
        {
            response = new GeminiAllowResponse { Decision = "allow" };
        }
        else
        {
            var systemMessage = "Project declaration identity could not be preserved.\n" +
                                "- Declarations have no IDs in source; tooling maintains .calor/ids.json\n" +
                                "- Use transactional rename/move tools to preserve exact identity\n" +
                                "- Run `calor ids sync .` to recover pending transactions\n" +
                                "- Resolve ambiguous edits explicitly; never choose an ID by guesswork";
            response = new GeminiDenyResponse
            {
                Decision = "deny",
                Reason = blockReason ?? "ID validation failed",
                SystemMessage = systemMessage
            };
        }

        Console.WriteLine(JsonSerializer.Serialize(response, JsonOutputOptions));
    }

    /// <summary>
    /// Validates proposed source against registered project identity without writing source or sidecar.
    /// Returns (0, null) to allow, (1, reason) to block.
    /// </summary>
    public static (int ExitCode, string? BlockReason) ValidateIds(string toolInputJson)
    {
        try
        {
            var input = JsonSerializer.Deserialize<WriteToolInput>(toolInputJson, JsonOptions);

            if (input == null)
            {
                return (0, null);
            }

            var path = input.FilePathSnake ?? input.FilePathCamel;
            var content = input.Content;

            // Only validate .calr files
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".calr", StringComparison.OrdinalIgnoreCase))
            {
                return (0, null);
            }

            if (string.IsNullOrEmpty(content))
            {
                return (0, null);
            }

            // Parse the content to scan IDs
            var diagnostics = new DiagnosticBag();
            diagnostics.SetFilePath(path);

            var lexer = new Lexer(content, diagnostics);
            var tokens = lexer.TokenizeAllForParser();

            if (diagnostics.HasErrors)
            {
                // Can't parse, allow but don't validate IDs
                return (0, null);
            }

            var parser = new Parser(tokens, diagnostics);
            var module = parser.Parse();

            if (diagnostics.HasErrors)
            {
                // Can't parse, allow but don't validate IDs
                return (0, null);
            }

            // Read-only reconciliation rejects ambiguous continuity and invalid identity storage.
            DeclarationIdentityStore.AttachIfRegistered(Path.GetFullPath(path), content, module);
            return (0, null);
        }
        catch (DeclarationIdentityException ex)
        {
            return (1, $"BLOCKED: {ex.Message}");
        }
        catch (JsonException)
        {
            return (0, null);
        }
        catch (Exception)
        {
            // On any error, allow the operation
            return (0, null);
        }
    }

    /// <summary>
    /// Tracks a hook allow/block decision in telemetry.
    /// Only tracks .calr and .cs files (skips irrelevant file types).
    /// </summary>
    private static void TrackHookDecision(string hookName, string toolInputJson, int exitCode, bool isGemini)
    {
        try
        {
            var telemetry = CalorTelemetry.IsInitialized ? CalorTelemetry.Instance : null;
            if (telemetry == null) return;

            // Extract file path and extension
            var input = JsonSerializer.Deserialize<WriteToolInput>(toolInputJson, JsonOptions);
            var path = input?.FilePathSnake ?? input?.FilePathCamel ?? "";
            var ext = Path.GetExtension(path).ToLowerInvariant();

            // Only track .calr and .cs files — skip irrelevant types
            if (ext != ".calr" && ext != ".cs")
                return;

            var agent = isGemini ? "gemini" : "claude";

            // Discover project config for agent info
            var discovered = CalorConfigManager.Discover(
                !string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(Path.GetDirectoryName(path)))
                    ? path
                    : Directory.GetCurrentDirectory());
            if (discovered != null)
                telemetry.SetAgents(CalorConfigManager.GetAgentString(discovered.Value.Config));

            var decision = exitCode == 0 ? "allow" : "block";
            var eventName = exitCode == 0 ? "HookAllow" : "HookBlock";

            telemetry.TrackEvent(eventName, new Dictionary<string, string>
            {
                ["hook"] = hookName,
                ["decision"] = decision,
                ["fileExtension"] = ext,
                ["agent"] = agent
            });
        }
        catch
        {
            // Never crash the hook
        }
    }
}
