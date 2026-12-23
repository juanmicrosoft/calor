// C# twin of missing-case/GateWithoutClosed: the same control flow, types and API calls as the Calor function.
using System;

namespace MissingCaseCases;

public enum Signal
{
    Red,
    Amber,
    Green,
}

public static class Functions
{
    public static string GateWithoutClosed(bool open)
    {
        return open switch { true => "open" };
    }
}
