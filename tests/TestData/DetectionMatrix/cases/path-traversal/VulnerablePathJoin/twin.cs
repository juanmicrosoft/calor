// C# twin of path-traversal/VulnerablePathJoin: the same control flow, types and API calls as the Calor function.
using System.IO;

namespace PathTraversalBenchmark;

public static class Functions
{
    public static string VulnerablePathJoin(string user_path)
    {
        string basePath = "/var/data";
        string fullPath = Path.Combine(basePath, user_path);
        string content = File.ReadAllText(fullPath);
        return content;
    }
}
