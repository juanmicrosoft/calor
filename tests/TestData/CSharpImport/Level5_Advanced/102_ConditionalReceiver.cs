using System;

public static class ConditionalReceiver
{
    public static bool Matches(string source)
    {
        return Apply(s => s
#if FEATURE_SPAN
            .AsSpan()
#endif
            .StartsWith(source));
    }

    private static bool Apply(Func<string, bool> predicate) => predicate("input");
}
