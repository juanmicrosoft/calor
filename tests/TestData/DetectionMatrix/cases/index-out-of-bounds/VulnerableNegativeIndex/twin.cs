// C# twin of index-out-of-bounds/VulnerableNegativeIndex: the same control flow, types and API calls as the Calor function.
using System;

namespace BoundsViolationBenchmark;

public static class Functions
{
    public static int VulnerableNegativeIndex(int offset, int startIndex, int[] items)
    {
        int index = startIndex - offset;
        return items[index];
    }
}
