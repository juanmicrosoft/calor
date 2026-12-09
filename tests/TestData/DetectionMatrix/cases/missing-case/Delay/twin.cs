// C# twin of missing-case/Delay: the same control flow, types and API calls as the Calor function.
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
    public static int Delay(Signal signal)
    {
        int seconds = 0;
        switch (signal)
        {
            case Signal.Red:
                seconds = 30;
                break;
            case Signal.Amber:
                seconds = 5;
                break;
            default:
                seconds = 1;
                break;
        }
        return seconds;
    }
}
