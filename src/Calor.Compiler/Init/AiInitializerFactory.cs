using System.Text.Json.Nodes;

namespace Calor.Compiler.Init;

/// <summary>
/// Factory for creating AI-specific initializers.
/// </summary>
public static class AiInitializerFactory
{
    /// <summary>
    /// Supported AI agent types.
    /// </summary>
    public static readonly string[] SupportedAgents = { "claude", "codex", "gemini", "github" };

    /// <summary>
    /// Creates an initializer for the specified AI agent.
    /// </summary>
    /// <param name="agentType">The AI agent type (e.g., "claude", "codex", "gemini", "github").</param>
    /// <returns>An initializer for the specified agent.</returns>
    /// <exception cref="ArgumentException">If the agent type is not recognized.</exception>
    public static IAiInitializer Create(string agentType) => Create(agentType, inlinePrimer: false);

    internal static IAiInitializer Create(string agentType, bool inlinePrimer)
    {
        return agentType.ToLowerInvariant() switch
        {
            "claude" => new ClaudeInitializer { InlinePrimer = inlinePrimer },
            "codex" => new CodexInitializer { InlinePrimer = inlinePrimer },
            "gemini" => new GeminiInitializer { InlinePrimer = inlinePrimer },
            "github" => new GitHubCopilotInitializer { InlinePrimer = inlinePrimer },
            _ => throw new ArgumentException(
                $"Unknown AI agent type: '{agentType}'. Supported types: {string.Join(", ", SupportedAgents)}",
                nameof(agentType))
        };
    }

    private static readonly Lazy<JsonObject> AgentEntries = new(() =>
        JsonNode.Parse(EmbeddedResourceHelper.ReadResource("Calor.Compiler.Resources.agents.json"))?.AsObject()
        ?? throw new InvalidDataException("agents.json must be a JSON object."));

    private static JsonNode Entry(string agentType) =>
        AgentEntries.Value[agentType.ToLowerInvariant()]
        ?? throw new ArgumentException($"Unknown AI agent type: '{agentType}'.", nameof(agentType));

    /// <summary>
    /// Whether <c>calor init --ai &lt;agent&gt;</c> inlines the primer when <c>--primer</c> is omitted.
    /// Read from the agent's <c>defaultPrimer</c> in the teaching reference (#1650), which holds the
    /// default decision 1 of <c>docs/plans/0.32-delivery-and-budget-record.md</c> set (#1823). When the
    /// #1820 table records a client as reading <c>calor://primer</c>, change its entry there.
    /// </summary>
    internal static bool DefaultInlinePrimer(string agentType) =>
        Entry(agentType)["defaultPrimer"]!.GetValue<string>() == "inline";

    /// <summary>The instruction file the agent's initializer writes, relative to the project.</summary>
    internal static string InstructionFile(string agentType) =>
        Entry(agentType)["instructionFile"]!.GetValue<string>();

    /// <summary>Whether <c>calor init</c> installs a write hook for the agent.</summary>
    internal static bool InstallsWriteHook(string agentType) =>
        Entry(agentType)["writeHook"]!.GetValue<bool>();

    /// <summary>
    /// Checks if the specified agent type is supported.
    /// </summary>
    public static bool IsSupported(string agentType)
    {
        return SupportedAgents.Contains(agentType.ToLowerInvariant());
    }
}
