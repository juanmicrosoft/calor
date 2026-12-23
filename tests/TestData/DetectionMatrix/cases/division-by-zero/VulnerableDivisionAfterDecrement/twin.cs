// C# twin of division-by-zero/VulnerableDivisionAfterDecrement: the same control flow, types and API calls as the Calor function.
using System;

namespace DivByZeroBenchmark;

public static class Functions
{
    public static int VulnerableDivisionAfterDecrement(int x, int y)
    {
        int divisor = y - 1;
        return x / divisor;
    }
}
