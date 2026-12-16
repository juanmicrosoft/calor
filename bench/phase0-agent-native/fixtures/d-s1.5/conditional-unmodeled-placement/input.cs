using System;
public static class ConditionalReceiver
{
    public static int Get()
    {
        return Check(s => s
#if FEATURE
            .Trim()
#endif
            .StartsWith("x"));
    }

    private static int Check(Func<string, bool> predicate) => predicate(" x") ? 1 : 0;
}
