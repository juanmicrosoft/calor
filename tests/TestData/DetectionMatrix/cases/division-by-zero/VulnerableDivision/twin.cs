// C# twin of division-by-zero/VulnerableDivision: the same control flow, types and API calls as the Calor function.
using System;

namespace DivByZeroBenchmark;

public static class Functions
{
    public static int VulnerableDivision(int x, int y)
    {
        return x / y;
    }
}
