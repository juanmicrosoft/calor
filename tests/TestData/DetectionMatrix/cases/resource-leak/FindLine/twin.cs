// C# twin of resource-leak/FindLine: the same control flow, types and API calls as the Calor function.
using System;
using System.IO;

namespace ResourceLeakCases;

public static class Functions
{
    public static string FindLine(string path, string key)
    {
        using (StreamReader reader = new StreamReader(path))
        {
            string? line = reader.ReadLine();
            while (line != null)
            {
                if (line.StartsWith(key))
                {
                    return line;
                }
                line = reader.ReadLine();
            }
        }
        return "";
    }
}
