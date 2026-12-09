// C# twin of resource-leak/ParseNumber: the same control flow, types and API calls as the Calor function.
using System;
using System.IO;

namespace ResourceLeakCases;

public static class Functions
{
    public static int ParseNumber(string path)
    {
        StreamReader reader = new StreamReader(path);
        try
        {
            return int.Parse(reader.ReadToEnd());
        }
        finally
        {
            reader.Dispose();
        }
    }
}
