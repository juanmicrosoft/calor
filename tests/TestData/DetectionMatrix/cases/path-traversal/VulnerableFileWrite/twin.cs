// C# twin of path-traversal/VulnerableFileWrite: the same control flow, types and API calls as the Calor function.
using System.IO;

namespace PathTraversalBenchmark;

public static class Functions
{
    public static void VulnerableFileWrite(string user_input, string content)
    {
        string path = "/uploads/" + user_input;
        File.WriteAllText(path, content);
    }
}
