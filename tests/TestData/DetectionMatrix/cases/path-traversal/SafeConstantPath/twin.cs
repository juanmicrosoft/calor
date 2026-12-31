// C# twin of path-traversal/SafeConstantPath: the same control flow, types and API calls as the Calor function.
using System.IO;

namespace PathTraversalBenchmark;

public static class Functions
{
    public static string SafeConstantPath()
    {
        string path = "/etc/app/config.json";
        string content = File.ReadAllText(path);
        return content;
    }
}
