// C# twin of resource-leak/WholeText: the same control flow, types and API calls as the Calor function.
using System;
using System.IO;

namespace ResourceLeakCases;

public static class Functions
{
    public static string WholeText(string path)
    {
        using (StreamReader reader = File.OpenText(path))
        {
            return reader.ReadToEnd();
        }
    }
}
