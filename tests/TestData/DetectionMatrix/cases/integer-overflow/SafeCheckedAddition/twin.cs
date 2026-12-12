// C# twin of integer-overflow/SafeCheckedAddition: the same control flow, types and API calls as the Calor function.
using System;

namespace OverflowBenchmark;

public static class Functions
{
    public static int SafeCheckedAddition(int a, int b)
    {
        int result = 0;
        checked { result = a + b; }
        return result;
    }
}
