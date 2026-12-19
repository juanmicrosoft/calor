// C# twin of index-out-of-bounds/VulnerableLoopBeyondLength: the same control flow, types and API calls as the Calor function.
using System;

namespace BoundsViolationBenchmark;

public static class Functions
{
    public static int VulnerableLoopBeyondLength(int n, int[] items)
    {
        int sum = 0;
        for (int i = 0; i <= n; i++)
        {
            int val = items[i];
            sum += val;
        }
        return sum;
    }
}
