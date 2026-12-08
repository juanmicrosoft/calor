// C# twin of path-traversal/SafeWhitelistedPath: the same control flow, types and API calls as the Calor function.
using System.IO;

namespace PathTraversalBenchmark;

public static class Functions
{
    public static string SafeWhitelistedPath(string user_input)
    {
        if (user_input == "index.html")
        {
            return File.ReadAllText("/app/public/index.html");
        }
        if (user_input == "about.html")
        {
            return File.ReadAllText("/app/public/about.html");
        }
        return "";
    }
}
