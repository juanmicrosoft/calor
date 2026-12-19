// C# twin of division-by-zero/SafeDivisionWithGuard: the same control flow, types and API calls as the Calor function.
using System;

namespace DivByZeroBenchmark;

public static class Functions
{
    public static int SafeDivisionWithGuard(int x, int y)
    {
        if (y != 0)
        {
            return x / y;
        }
        else
        {
            return 0;
        }
    }
}
