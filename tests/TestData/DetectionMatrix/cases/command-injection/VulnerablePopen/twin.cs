// C# twin of command-injection/VulnerablePopen: the same control flow, types and API calls as the Calor function.
using System.Diagnostics;

namespace CommandInjectionBenchmark;

public static class Functions
{
    public static string VulnerablePopen(string user_input)
    {
        string cmd = "cat " + user_input;
        string slashes = cmd.Replace("\\", "\\\\");
        string argument = slashes.Replace("\"", "\\\"");
        var result = Process.Start("/bin/sh", "-c \"" + (argument + "\""));
        return "";
    }
}
