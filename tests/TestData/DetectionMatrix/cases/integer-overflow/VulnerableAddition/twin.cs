// C# twin of integer-overflow/VulnerableAddition: the same control flow, types and API calls as the Calor function.
using System;

namespace OverflowBenchmark;

public static class Functions
{
    public static int VulnerableAddition(int a, int b)
    {
        return a + b;
    }
}
