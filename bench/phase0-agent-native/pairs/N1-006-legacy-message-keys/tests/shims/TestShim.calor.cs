// Shim (harness-provided, fixed, not agent-editable). Identical in both arms:
// the language classes are internal in the converted library and in the
// migrated Calor, and both emit FluentValidation.Resources.<Name>Language, so
// the shim binds to the built Src assembly by name.
using System.Reflection;

namespace LegacyKeys.HeldOut;

internal static class TestShim
{
    private static readonly Assembly Src = Assembly.Load("Src");

    public static string? Translate(string language, string? key)
    {
        var type = Src.GetType("FluentValidation.Resources." + language + "Language", throwOnError: true)!;
        var method = type.GetMethod("GetTranslation", BindingFlags.Public | BindingFlags.Static, new[] { typeof(string) })
            ?? throw new MissingMethodException(type.FullName, "GetTranslation(string)");
        return (string?)method.Invoke(null, new object?[] { key });
    }
}
