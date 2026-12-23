// C# twin of index-out-of-bounds/SafeLoopWithinBounds: the same control flow, types and API calls as the Calor function.
using System;

namespace BoundsViolationBenchmark;

public static class Functions
{
    public static int SafeLoopWithinBounds(int[] items)
    {
        int len = items.Length;
        int upper = len - 1;
        int sum = 0;
        for (int i = 0; i <= upper; i++)
        {
            int val = items[i];
            sum += val;
        }
        return sum;
    }
}
