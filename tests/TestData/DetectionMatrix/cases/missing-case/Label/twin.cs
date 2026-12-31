// C# twin of missing-case/Label: the same control flow, types and API calls as the Calor function.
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
    public static string Label(Signal signal)
    {
        return signal switch { Signal.Red => "stop", Signal.Amber => "wait", Signal.Green => "go", _ => "unknown" };
    }
}
