// C# twin of command-injection/ListWithoutShell: the same control flow, types and API calls as the Calor function.
using System.Diagnostics;

namespace CommandInjectionCases;

public static class Functions
{
    public static int ListWithoutShell(string user_input)
    {
        string[] arguments = new string[] { "-la", user_input };
        Process.Start("ls", arguments);
        return 0;
    }
}
