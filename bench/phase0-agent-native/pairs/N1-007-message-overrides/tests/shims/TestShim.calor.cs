// Shim (harness-provided, fixed, not agent-editable). Identical in both arms:
// the language classes are internal in the converted library and in the
// migrated Calor, and both emit FluentValidation.Resources.<Name>Language, so
// the shim binds to the built Src assembly by name.
using System.Reflection;

namespace MessageOverrides.HeldOut;

internal static class TestShim
{
    private static readonly Assembly Src = Assembly.Load("Src");

    private static object? Call(string language, string name, Type[] parameters, object?[] arguments)
    {
        var type = Src.GetType("FluentValidation.Resources." + language + "Language", throwOnError: true)!;
        var method = type.GetMethod(name, BindingFlags.Public | BindingFlags.Static, parameters)
            ?? throw new MissingMethodException(type.FullName, name);
        return method.Invoke(null, arguments);
    }

    public static string? GetTranslation(string language, string? key)
        => (string?)Call(language, "GetTranslation", new[] { typeof(string) }, new object?[] { key });

    public static void SetOverride(string language, string path, string key, string message)
        => Call(language, "SetOverride", new[] { typeof(string), typeof(string), typeof(string) }, new object?[] { path, key, message });

    public static string? Translate(string language, string path, string key)
        => (string?)Call(language, "Translate", new[] { typeof(string), typeof(string) }, new object?[] { path, key });

    public static void RemoveOverride(string language, string path, string key)
        => Call(language, "RemoveOverride", new[] { typeof(string), typeof(string) }, new object?[] { path, key });

    public static int CountOverrides(string language, string path)
        => (int)Call(language, "CountOverrides", new[] { typeof(string) }, new object?[] { path })!;
}
