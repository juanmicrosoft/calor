using System.Reflection;

namespace Calor.Compiler.Init;

/// <summary>
/// Utility for reading embedded resources from the calor assembly.
/// </summary>
public static class EmbeddedResourceHelper
{
    private static readonly Assembly Assembly = typeof(EmbeddedResourceHelper).Assembly;

    /// <summary>
    /// Reads an embedded resource as a string.
    /// </summary>
    /// <param name="name">The logical name of the resource (e.g., "Calor.Compiler.Resources.Templates.CLAUDE.md.template")</param>
    /// <returns>The resource content as a string.</returns>
    /// <exception cref="InvalidOperationException">If the resource is not found.</exception>
    public static string ReadResource(string name)
    {
        using var stream = Assembly.GetManifestResourceStream(name);
        if (stream == null)
        {
            var available = string.Join(", ", Assembly.GetManifestResourceNames());
            throw new InvalidOperationException(
                $"Embedded resource '{name}' not found. Available resources: {available}");
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Gets the informational version of the calor assembly.
    /// </summary>
    /// <returns>The version string (e.g., "0.1.2").</returns>
    public static string GetVersion()
    {
        var attr = Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (attr != null)
        {
            // Remove any build metadata (e.g., "+abc123") from the version
            var version = attr.InformationalVersion;
            var plusIndex = version.IndexOf('+');
            return plusIndex >= 0 ? version[..plusIndex] : version;
        }

        // Fall back to assembly version
        var assemblyVersion = Assembly.GetName().Version;
        return assemblyVersion?.ToString(3) ?? "0.0.0";
    }

    /// <summary>
    /// Reads a template file from embedded resources.
    /// </summary>
    /// <param name="filename">The template filename (e.g., "CLAUDE.md.template")</param>
    /// <returns>The template content.</returns>
    public static string ReadTemplate(string filename)
    {
        return ReadResource($"Calor.Compiler.Resources.Templates.{filename}");
    }

    private const string InlineRule = "Rule 0: Read the primer below before writing Calor";

    internal static string AgentSection(string filename, string version, bool inlinePrimer)
    {
        var template = ReadTemplate(filename).Replace("{{VERSION}}", version);
        if (!inlinePrimer)
            return template;

        const string pointer = "Rule 0: Read `calor://primer` before writing Calor";
        const string end = "<!-- END CalorC SECTION -->";
        if (!template.Contains(pointer, StringComparison.Ordinal) || !template.Contains(end, StringComparison.Ordinal))
            throw new InvalidDataException($"Cannot inline the primer: {filename} lacks the pointer or end marker.");
        return template.Replace(pointer, InlineRule).Replace(end, Mcp.McpMessageHandler.GetPrimerContentPublic() + end);
    }

    internal static string ReplaceAgentSection(string existing, int start, int end, string section)
    {
        var suffix = existing[end..];
        // The newline after the end marker belongs to the existing file. Do not double it on a mode switch.
        if ((suffix.StartsWith('\n') || suffix.StartsWith('\r')) &&
            (section.Contains(InlineRule, StringComparison.Ordinal) || existing.AsSpan(start, end - start).Contains(InlineRule, StringComparison.Ordinal)))
            section = section.TrimEnd('\r', '\n');
        return existing[..start] + section + suffix;
    }
}
