// C# twin of missing-case/Sign: the same control flow, types and API calls as the Calor function.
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
    public static int Sign(int value)
    {
        return value switch { < 0 => -1, > 0 => 1, _ => 0 };
    }
}
