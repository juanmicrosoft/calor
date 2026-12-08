// C# twin of index-out-of-bounds/SafeClampedIndex: the same control flow, types and API calls as the Calor function.
using System;

namespace BoundsViolationBenchmark;

public static class Functions
{
    public static int SafeClampedIndex(int index, int[] items)
    {
        if (items.Length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(items));
        }
        int len = items.Length;
        int minIdx = Math.Max(index, 0);
        int safeIdx = Math.Min(minIdx, len - 1);
        return items[safeIdx];
    }
}
