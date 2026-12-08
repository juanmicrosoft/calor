// C# twin of index-out-of-bounds/SafeWithPrecondition: the same control flow, types and API calls as the Calor function.
using System;

namespace BoundsViolationBenchmark;

public static class Functions
{
    public static int SafeWithPrecondition(int index, int[] items)
    {
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }
        if (index >= items.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(items));
        }
        return items[index];
    }
}
