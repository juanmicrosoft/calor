// C# twin of missing-case/Gate: the same control flow, types and API calls as the Calor function.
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
    public static string Gate(bool open)
    {
        return open switch { true => "open", false => "closed" };
    }
}
