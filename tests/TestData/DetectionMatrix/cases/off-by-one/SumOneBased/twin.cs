// C# twin of off-by-one/SumOneBased: the same control flow, types and API calls as the Calor function.
using System;

namespace OffByOneCases;

public static class Functions
{
    public static int SumOneBased(int[] items)
    {
        int sum = 0;
        for (int position = 1; position <= items.Length; position++)
        {
            sum += items[position - 1];
        }
        return sum;
    }
}
