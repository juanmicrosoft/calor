// C# twin of off-by-one/SumOfGaps: the same control flow, types and API calls as the Calor function.
using System;

namespace OffByOneCases;

public static class Functions
{
    public static int SumOfGaps(int[] items)
    {
        int sum = 0;
        for (int i = 0; i <= items.Length - 2; i++)
        {
            sum = sum + items[i + 1] - items[i];
        }
        return sum;
    }
}
