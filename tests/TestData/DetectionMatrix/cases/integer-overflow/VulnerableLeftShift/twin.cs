// C# twin of integer-overflow/VulnerableLeftShift: the same control flow, types and API calls as the Calor function.
using System;

namespace OverflowBenchmark;

public static class Functions
{
    public static int VulnerableLeftShift(int x, int n)
    {
        return x << n;
    }
}
