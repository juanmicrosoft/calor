// C# twin of index-out-of-bounds/VulnerableArrayAccess: the same control flow, types and API calls as the Calor function.
using System;

namespace BoundsViolationBenchmark;

public static class Functions
{
    public static int VulnerableArrayAccess(int index, int[] items)
    {
        return items[index];
    }
}
