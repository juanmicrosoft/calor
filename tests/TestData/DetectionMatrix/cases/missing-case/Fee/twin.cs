// C# twin of missing-case/Fee: the same control flow, types and API calls as the Calor function.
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
    public static int Fee(Signal signal)
    {
        if (signal == Signal.Red)
        {
            return 100;
        }
        else if (signal == Signal.Amber)
        {
            return 50;
        }
        else
        {
            return 0;
        }
    }
}
