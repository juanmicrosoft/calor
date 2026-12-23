// C# twin of index-out-of-bounds/SafeBoundsCheck: the same control flow, types and API calls as the Calor function.
using System;

namespace BoundsViolationBenchmark;

public static class Functions
{
    public static int SafeBoundsCheck(int index, int[] items)
    {
        int len = items.Length;
        if (index >= 0 && index < len)
        {
            return items[index];
        }
        else
        {
            return -1;
        }
    }
}
