// C# twin of integer-overflow/SafeBoundedAccumulator: the same control flow, types and API calls as the Calor function.
using System;

namespace OverflowBenchmark;

public static class Functions
{
    public static int SafeBoundedAccumulator()
    {
        int sum = 0;
        for (int i = 1; i <= 100; i++)
        {
            sum += i;
        }
        return sum;
    }
}
