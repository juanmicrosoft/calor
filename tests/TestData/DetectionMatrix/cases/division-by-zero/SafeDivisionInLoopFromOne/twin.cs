// C# twin of division-by-zero/SafeDivisionInLoopFromOne: the same control flow, types and API calls as the Calor function.
using System;

namespace DivByZeroBenchmark;

public static class Functions
{
    public static int SafeDivisionInLoopFromOne(int n)
    {
        int result = 0;
        for (int i = 1; i <= n; i++)
        {
            result += 100 / i;
        }
        return result;
    }
}
