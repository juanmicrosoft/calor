// C# twin of null-dereference/SafeOrDefault: the same control flow, types and API calls as the Calor function.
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
    public static int SafeOrDefault(int key, Dictionary<int, BenchmarkText?> dict, BenchmarkText fallback)
    {
        BenchmarkText result = dict.GetValueOrDefault(key) ?? fallback;
        return result.Size;
    }
}
