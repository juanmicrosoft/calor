// C# twin of integer-overflow/SafeSmallValues: the same control flow, types and API calls as the Calor function.
using System;

namespace OverflowBenchmark;

public static class Functions
{
    public static int SafeSmallValues(int x)
    {
        if (x >= 1000 || x <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }
        return x * 100;
    }
}
