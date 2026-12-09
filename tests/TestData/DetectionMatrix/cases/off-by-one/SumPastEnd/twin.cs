// C# twin of off-by-one/SumPastEnd: the same control flow, types and API calls as the Calor function.
using System;

namespace OffByOneCases;

public static class Functions
{
    public static int SumPastEnd(int[] items)
    {
        int sum = 0;
        for (int i = 0; i <= items.Length; i++)
        {
            sum += items[i];
        }
        return sum;
    }
}
