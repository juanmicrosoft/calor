// C# twin of command-injection/SafeEscapedCommand: the same control flow, types and API calls as the Calor function.
using System.Diagnostics;

namespace CommandInjectionBenchmark;

public static class Functions
{
    public static int SafeEscapedCommand(string user_input)
    {
        string quoted = user_input.Replace("'", "'\\''");
        string safe = "'" + (quoted + "'");
        string cmd = "echo " + safe;
        string slashes = cmd.Replace("\\", "\\\\");
        string argument = slashes.Replace("\"", "\\\"");
        Process.Start("/bin/sh", "-c \"" + (argument + "\""));
        return 0;
    }
}
