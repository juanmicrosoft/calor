// C# twin of off-by-one/SumMissingLast: the same control flow, types and API calls as the Calor function.
using System;

namespace OffByOneCases;

public static class Functions
{
    public static int SumMissingLast(int[] items)
    {
        int sum = 0;
        for (int i = 0; i <= items.Length - 2; i++)
        {
            sum += items[i];
        }
        return sum;
    }
}
