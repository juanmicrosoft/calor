// C# twin of index-out-of-bounds/VulnerableOffByOne: the same control flow, types and API calls as the Calor function.
using System;

namespace BoundsViolationBenchmark;

public static class Functions
{
    public static int VulnerableOffByOne(int[] items)
    {
        int len = items.Length;
        int sum = 0;
        int end = len + 1;
        for (int i = 0; i <= end; i++)
        {
            int val = items[i];
            sum += val;
        }
        return sum;
    }
}
