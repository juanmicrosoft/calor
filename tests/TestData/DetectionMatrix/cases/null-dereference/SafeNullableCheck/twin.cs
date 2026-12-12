// C# twin of null-dereference/SafeNullableCheck: the same control flow, types and API calls as the Calor function.
using System;
using System.Collections.Generic;

namespace NullDerefBenchmark;

public class BenchmarkNode
{
    public BenchmarkNode? Inner;
    public string? Value;
}

public class BenchmarkText
{
    public int Size;
}

public static class Functions
{
    public static int SafeNullableCheck(int? maybeValue)
    {
        if (maybeValue != null)
        {
            return maybeValue ?? 0;
        }
        else
        {
            return 0;
        }
    }
}
