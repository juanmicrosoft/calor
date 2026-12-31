// C# twin of path-traversal/SafeSanitizedPath: the same control flow, types and API calls as the Calor function.
using System.IO;

namespace PathTraversalBenchmark;

public static class Functions
{
    public static string SafeSanitizedPath(string user_input)
    {
        string sanitized = Path.GetFileName(user_input) ?? "";
        if (sanitized == "." || sanitized == "..")
        {
            return "";
        }
        string basePath = "/safe/directory/";
        string fullPath = basePath + sanitized;
        string content = File.ReadAllText(fullPath);
        return content;
    }
}
