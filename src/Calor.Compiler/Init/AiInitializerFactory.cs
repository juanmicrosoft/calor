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

    /// <summary>
    /// Whether <c>calor init --ai &lt;agent&gt;</c> inlines the primer when <c>--primer</c> is omitted.
    /// Set per agent by decision 1 of <c>docs/plans/0.32-delivery-and-budget-record.md</c> (#1823):
    /// no client is recorded as reading <c>calor://primer</c> in the #1820 table, and a client not
    /// shown to read it gets the inlined primer.
    /// </summary>
    internal static bool DefaultInlinePrimer(string agentType) => agentType.ToLowerInvariant() switch
    {
        "claude" => true,
        "codex" => true,
        "gemini" => true,
        "github" => true,
        _ => throw new ArgumentException($"Unknown AI agent type: '{agentType}'.", nameof(agentType))
    };

    /// <summary>
    /// Checks if the specified agent type is supported.
    /// </summary>
    public static bool IsSupported(string agentType)
    {
        return SupportedAgents.Contains(agentType.ToLowerInvariant());
    }
}
