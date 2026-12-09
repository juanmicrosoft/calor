// C# twin of resource-leak/ParseNumberUnprotected: the same control flow, types and API calls as the Calor function.
using System;
using System.IO;

namespace ResourceLeakCases;

public static class Functions
{
    public static int ParseNumberUnprotected(string path)
    {
        StreamReader reader = new StreamReader(path);
        int value = int.Parse(reader.ReadToEnd());
        reader.Dispose();
        return value;
    }
}
