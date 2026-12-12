// C# twin of division-by-zero/SafeDivisionByLiteral: the same control flow, types and API calls as the Calor function.
using System;

namespace DivByZeroBenchmark;

public static class Functions
{
    public static int SafeDivisionByLiteral(int x)
    {
        return x / 2;
    }
}
