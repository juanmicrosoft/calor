// C# twin of division-by-zero/DivisionInCappedLoop: the same control flow, types and API calls as the Calor function.
using System;

namespace DivisionByZeroCases;

public static class Functions
{
    public static int DivisionInCappedLoop(int n)
    {
        int count = Math.Min(n, 1000);
        int result = 0;
        for (int i = 1; i <= count; i++)
        {
            result += 100 / i;
        }
        return result;
    }
}
