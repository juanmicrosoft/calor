// C# twin of off-by-one/LastElement: the same control flow, types and API calls as the Calor function.
using System;

namespace OffByOneCases;

public static class Functions
{
    public static int LastElement(int[] items)
    {
        if (items.Length == 0)
        {
            return 0;
        }
        return items[items.Length - 1];
    }
}
