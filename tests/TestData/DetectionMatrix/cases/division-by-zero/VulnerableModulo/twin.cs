// C# twin of division-by-zero/VulnerableModulo: the same control flow, types and API calls as the Calor function.
using System;

namespace DivByZeroBenchmark;

public static class Functions
{
    public static int VulnerableModulo(int a, int b)
    {
        return a % b;
    }
}
