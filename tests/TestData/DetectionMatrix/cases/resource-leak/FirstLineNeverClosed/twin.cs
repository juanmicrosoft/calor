// C# twin of resource-leak/FirstLineNeverClosed: the same control flow, types and API calls as the Calor function.
using System;
using System.IO;

namespace ResourceLeakCases;

public static class Functions
{
    public static string? FirstLineNeverClosed(string path)
    {
        StreamReader reader = new StreamReader(path);
        return reader.ReadLine();
    }
}
