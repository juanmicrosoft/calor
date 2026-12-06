using System.Text.Json;
using System.Text.Json.Serialization;

namespace Calor.Compiler.Init;

/// <summary>
/// Initializer for Google Gemini CLI AI agent.
/// Creates GEMINI.md project file and configures hooks to enforce Calor-first development.
/// MCP tools provide syntax guidance on-demand (replacing skill files).
/// Unlike Codex, Gemini CLI supports hooks (as of v0.26.0+).
/// </summary>
public class GeminiInitializer : IAiInitializer
{
    private const string SectionStart = "<!-- BEGIN CalorC SECTION - DO NOT EDIT -->";
    private const string SectionEnd = "<!-- END CalorC SECTION -->";

    public string AgentName => "Google Gemini";
    internal bool InlinePrimer { get; init; }

    public async Task<InitResult> InitializeAsync(string targetDirectory, bool force)
    {
        var createdFiles = new List<string>();
        var updatedFiles = new List<string>();
        var warnings = new List<string>();

        try
        {
            // Create or update GEMINI.md from template with section-aware handling
            var geminiMdPath = Path.Combine(targetDirectory, "GEMINI.md");
            var version = EmbeddedResourceHelper.GetVersion();
            var calorSection = EmbeddedResourceHelper.AgentSection("GEMINI.md.template", version, InlinePrimer);

            var geminiMdResult = await UpdateGeminiMdAsync(geminiMdPath, calorSection);
            if (geminiMdResult == GeminiMdUpdateResult.Created)
            {
                createdFiles.Add(geminiMdPath);
            }
            else if (geminiMdResult == GeminiMdUpdateResult.Updated)
            {
                updatedFiles.Add(geminiMdPath);
            }

            // Ensure .gemini directory exists for settings.json
            Directory.CreateDirectory(Path.Combine(targetDirectory, ".gemini"));

            // Configure Gemini CLI hooks for Calor-first enforcement.
            // IMPORTANT: Hooks must run before MCP merge. On force + invalid JSON,
            // ConfigureHooksAsync overwrites with the template (which includes mcpServers),
            // so ConfigureMcpServersAsync will find calor already present and no-op.
            var settingsPath = Path.Combine(targetDirectory, ".gemini", "settings.json");
            var settingsResult = await ConfigureHooksAsync(settingsPath, force);
            if (settingsResult == HookSettingsResult.Created)
            {
                createdFiles.Add(settingsPath);
            }
            else if (settingsResult == HookSettingsResult.Updated)
            {
                updatedFiles.Add(settingsPath);
            }

            // Configure MCP servers in .gemini/settings.json (same file as hooks)
            var mcpResult = await ConfigureMcpServersAsync(settingsPath, force);
            if (mcpResult == McpConfigResult.Created)
            {
                if (!createdFiles.Contains(settingsPath))
                    createdFiles.Add(settingsPath);
            }
            else if (mcpResult == McpConfigResult.Updated)
            {
                if (!createdFiles.Contains(settingsPath) && !updatedFiles.Contains(settingsPath))
                    updatedFiles.Add(settingsPath);
            }

            var allModifiedFiles = createdFiles.Concat(updatedFiles).ToList();
            var messages = new List<string>();

            if (allModifiedFiles.Count > 0)
            {
                messages.Add($"Initialized Calor project for Google Gemini CLI (calor v{version})");
                messages.Add("  - MCP server 'calor' configured for AI agent tools (compile, verify, analyze, convert, typecheck)");
                messages.Add("");
                messages.Add("Calor-first enforcement is enabled via BeforeTool hooks.");
                messages.Add("Gemini CLI will automatically block .cs file creation.");
            }
            else
            {
                messages.Add("No files created (all files already exist). Use --force to overwrite.");
            }

            return new InitResult
            {
                Success = true,
                CreatedFiles = createdFiles,
                UpdatedFiles = updatedFiles,
                Warnings = warnings,
                Messages = messages
            };
        }
        catch (Exception ex)
        {
            return InitResult.Failed($"Failed to initialize: {ex.Message}");
        }
    }

    private enum GeminiMdUpdateResult
    {
        Created,
        Updated,
        Unchanged
    }

    private static async Task<GeminiMdUpdateResult> UpdateGeminiMdAsync(string path, string calorSection)
    {
        if (!File.Exists(path))
        {
            // No file exists - create with just the Calor section
            await File.WriteAllTextAsync(path, calorSection);
            return GeminiMdUpdateResult.Created;
        }

        var existingContent = await File.ReadAllTextAsync(path);
        var startIdx = existingContent.IndexOf(SectionStart, StringComparison.Ordinal);
        var endIdx = existingContent.IndexOf(SectionEnd, StringComparison.Ordinal);

        string newContent;
        if (startIdx >= 0 && endIdx > startIdx)
        {
            // Replace existing section
            newContent = EmbeddedResourceHelper.ReplaceAgentSection(existingContent, startIdx, endIdx + SectionEnd.Length, calorSection);
        }
        else
        {
            // Append section at the end
            newContent = existingContent.TrimEnd() + "\n\n" + calorSection + "\n";
        }

        // Normalize trailing whitespace for comparison
        if (newContent.TrimEnd() == existingContent.TrimEnd())
        {
            return GeminiMdUpdateResult.Unchanged;
        }

        await File.WriteAllTextAsync(path, newContent);
        return GeminiMdUpdateResult.Updated;
    }

    private enum HookSettingsResult
    {
        Created,
        Updated,
        Unchanged
    }

    private static async Task<HookSettingsResult> ConfigureHooksAsync(string settingsPath, bool force)
    {
        // Read the template for Gemini settings
        var templateContent = EmbeddedResourceHelper.ReadTemplate("gemini-settings.json.template");

        if (!File.Exists(settingsPath))
        {
            // Create new settings file with hook configuration from template
            await File.WriteAllTextAsync(settingsPath, templateContent);
            return HookSettingsResult.Created;
        }

        // If file exists, check if it already has our hook
        var existingContent = await File.ReadAllTextAsync(settingsPath);

        // Simple check: if our hook command is already present, don't modify
        if (existingContent.Contains("calor hook validate-write"))
        {
            return HookSettingsResult.Unchanged;
        }

        // File exists but doesn't have our hook - if force, overwrite
        if (force)
        {
            await File.WriteAllTextAsync(settingsPath, templateContent);
            return HookSettingsResult.Updated;
        }

        // Otherwise leave unchanged
        return HookSettingsResult.Unchanged;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private enum McpConfigResult
    {
        Created,
        Updated,
        Unchanged
    }

    private static async Task<McpConfigResult> ConfigureMcpServersAsync(string settingsPath, bool force)
    {
        var calorMcpConfig = new GeminiMcpServerConfig
        {
            Command = "calor",
            Args = new[] { "mcp", "--stdio" }
        };

        if (!File.Exists(settingsPath))
        {
            // Create new settings file with just MCP servers
            var settings = new GeminiSettings
            {
                McpServers = new Dictionary<string, GeminiMcpServerConfig>
                {
                    ["calor"] = calorMcpConfig
                }
            };
            await File.WriteAllTextAsync(settingsPath, JsonSerializer.Serialize(settings, JsonOptions));
            return McpConfigResult.Created;
        }

        var existingJson = await File.ReadAllTextAsync(settingsPath);
        GeminiSettings? existingSettings;

        try
        {
            existingSettings = JsonSerializer.Deserialize<GeminiSettings>(existingJson, JsonOptions);
        }
        catch (JsonException)
        {
            if (force)
            {
                // Can't parse - but we don't want to lose hooks, so just return unchanged
                // The hooks ConfigureHooksAsync with force already overwrote with template (which has mcpServers)
                return McpConfigResult.Unchanged;
            }
            return McpConfigResult.Unchanged;
        }

        existingSettings ??= new GeminiSettings();
        existingSettings.McpServers ??= new Dictionary<string, GeminiMcpServerConfig>();

        // Check if calor MCP server already exists
        if (existingSettings.McpServers.ContainsKey("calor"))
        {
            return McpConfigResult.Unchanged;
        }

        // Add calor MCP server
        existingSettings.McpServers["calor"] = calorMcpConfig;

        var newJson = JsonSerializer.Serialize(existingSettings, JsonOptions);

        if (newJson.TrimEnd() == existingJson.TrimEnd())
        {
            return McpConfigResult.Unchanged;
        }

        await File.WriteAllTextAsync(settingsPath, newJson);
        return McpConfigResult.Updated;
    }
}

// JSON structure classes for Gemini CLI settings (.gemini/settings.json)
internal class GeminiSettings
{
    [JsonPropertyName("mcpServers")]
    public Dictionary<string, GeminiMcpServerConfig>? McpServers { get; set; }

    [JsonPropertyName("hooks")]
    public JsonElement? Hooks { get; set; }

    // Preserve any other properties
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

internal class GeminiMcpServerConfig
{
    [JsonPropertyName("command")]
    public string? Command { get; set; }

    [JsonPropertyName("args")]
    public string[]? Args { get; set; }

    // Preserve any other properties (note: no "type" field - Gemini doesn't need it)
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}
