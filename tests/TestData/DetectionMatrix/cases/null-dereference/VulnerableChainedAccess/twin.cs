// C# twin of null-dereference/VulnerableChainedAccess: the same control flow, types and API calls as the Calor function.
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
    public static string? VulnerableChainedAccess(BenchmarkNode? obj)
    {
        BenchmarkNode? inner = obj.Inner;
        string? value = inner.Value;
        return value;
    }
}
