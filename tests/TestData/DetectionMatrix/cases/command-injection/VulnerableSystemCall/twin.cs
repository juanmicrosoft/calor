// C# twin of command-injection/VulnerableSystemCall: the same control flow, types and API calls as the Calor function.
using System.Diagnostics;

namespace CommandInjectionBenchmark;

public static class Functions
{
    public static int VulnerableSystemCall(string user_input)
    {
        string script = "python script.py --arg=" + user_input;
        string slashes = script.Replace("\\", "\\\\");
        string argument = slashes.Replace("\"", "\\\"");
        Process.Start("/bin/sh", "-c \"" + (argument + "\""));
        return 0;
    }
}
