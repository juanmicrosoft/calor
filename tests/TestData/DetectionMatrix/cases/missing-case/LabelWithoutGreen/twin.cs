// C# twin of missing-case/LabelWithoutGreen: the same control flow, types and API calls as the Calor function.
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
    public static string LabelWithoutGreen(Signal signal)
    {
        return signal switch { Signal.Red => "stop", Signal.Amber => "wait" };
    }
}
