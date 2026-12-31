// C# twin of command-injection/VulnerableShellExec: the same control flow, types and API calls as the Calor function.
using System.Diagnostics;

namespace CommandInjectionBenchmark;

public static class Functions
{
    public static int VulnerableShellExec(string user_input)
    {
        string cmd = "ls -la " + user_input;
        string slashes = cmd.Replace("\\", "\\\\");
        string argument = slashes.Replace("\"", "\\\"");
        Process.Start("/bin/sh", "-c \"" + (argument + "\""));
        return 0;
    }
}
