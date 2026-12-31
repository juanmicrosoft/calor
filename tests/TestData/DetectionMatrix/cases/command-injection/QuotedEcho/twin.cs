// C# twin of command-injection/QuotedEcho: the same control flow, types and API calls as the Calor function.
using System.Diagnostics;

namespace CommandInjectionCases;

public static class Functions
{
    public static int QuotedEcho(string user_input)
    {
        string quoted = user_input.Replace("'", "'\"'\"'");
        string safe = "'" + (quoted + "'");
        string cmd = "echo " + safe;
        string slashes = cmd.Replace("\\", "\\\\");
        string argument = slashes.Replace("\"", "\\\"");
        Process.Start("/bin/sh", "-c \"" + (argument + "\""));
        return 0;
    }
}
