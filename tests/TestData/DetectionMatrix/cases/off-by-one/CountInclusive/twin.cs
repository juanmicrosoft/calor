// C# twin of off-by-one/CountInclusive: the same control flow, types and API calls as the Calor function.
using System;

namespace OffByOneCases;

public static class Functions
{
    public static int CountInclusive(int low, int high)
    {
        if (high < low)
        {
            return 0;
        }
        return high - low + 1;
    }
}
