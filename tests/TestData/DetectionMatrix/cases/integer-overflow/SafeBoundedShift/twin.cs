// C# twin of integer-overflow/SafeBoundedShift: the same control flow, types and API calls as the Calor function.
using System;

namespace OverflowBenchmark;

public static class Functions
{
    public static int SafeBoundedShift(int x)
    {
        if (x < -536870912 || x > 536870911)
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }
        return x << 2;
    }
}
