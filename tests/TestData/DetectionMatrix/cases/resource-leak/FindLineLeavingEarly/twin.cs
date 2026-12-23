// C# twin of resource-leak/FindLineLeavingEarly: the same control flow, types and API calls as the Calor function.
using System;
using System.IO;

namespace ResourceLeakCases;

public static class Functions
{
    public static string FindLineLeavingEarly(string path, string key)
    {
        StreamReader reader = new StreamReader(path);
        string? line = reader.ReadLine();
        while (line != null)
        {
            if (line.StartsWith(key))
            {
                return line;
            }
            line = reader.ReadLine();
        }
        reader.Dispose();
        return "";
    }
}
