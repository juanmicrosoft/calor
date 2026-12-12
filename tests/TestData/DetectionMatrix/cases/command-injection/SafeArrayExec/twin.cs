// C# twin of command-injection/SafeArrayExec: the same control flow, types and API calls as the Calor function.
using System.Diagnostics;

namespace CommandInjectionBenchmark;

public static class Functions
{
    public static int SafeArrayExec(string user_input)
    {
        var startInfo = new ProcessStartInfo("ls");
        startInfo.UseShellExecute = false;
        startInfo.ArgumentList.Add("-la");
        startInfo.ArgumentList.Add(user_input);
        Process.Start(startInfo);
        return 0;
    }
}
