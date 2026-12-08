// C# twin of path-traversal/VulnerableFileRead: the same control flow, types and API calls as the Calor function.
using System.IO;

namespace PathTraversalBenchmark;

public static class Functions
{
    public static string VulnerableFileRead(string user_path)
    {
        string content = File.ReadAllText(user_path);
        return content;
    }
}
