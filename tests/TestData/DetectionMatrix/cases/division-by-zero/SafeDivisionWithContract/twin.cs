// C# twin of division-by-zero/SafeDivisionWithContract: the same control flow, types and API calls as the Calor function.
using System;

namespace DivByZeroBenchmark;

public static class Functions
{
    public static int SafeDivisionWithContract(int x, int y)
    {
        if (y <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(y));
        }
        return x / y;
    }
}
