// C# twin of resource-leak/ReadWhole: the same control flow, types and API calls as the Calor function.
using System;
using System.IO;

namespace ResourceLeakCases;

public static class Functions
{
    public static string ReadWhole(string path)
    {
        return File.ReadAllText(path);
    }
}
