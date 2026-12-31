// C# twin of command-injection/SafeWhitelistedCommand: the same control flow, types and API calls as the Calor function.
using System.Diagnostics;

namespace CommandInjectionBenchmark;

public static class Functions
{
    public static int SafeWhitelistedCommand(int option)
    {
        if (option == 1)
        {
            Process.Start("ls");
        }
        else if (option == 2)
        {
            Process.Start("pwd");
        }
        else
        {
            Process.Start("whoami");
        }
        return 0;
    }
}
