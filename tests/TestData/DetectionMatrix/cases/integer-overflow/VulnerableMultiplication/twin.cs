// C# twin of integer-overflow/VulnerableMultiplication: the same control flow, types and API calls as the Calor function.
using System;

namespace OverflowBenchmark;

public static class Functions
{
    public static int VulnerableMultiplication(int x, int y)
    {
        return x * y;
    }
}
