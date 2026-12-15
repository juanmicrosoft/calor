using System;

public class Resource : IDisposable
{
    private static int trace;
    private int digit;

    public Resource(int value)
    {
        digit = value;
    }

    public void Dispose()
    {
        trace = trace * 10 + digit;
    }

    private static void Use(bool fail)
    {
        using var first = new Resource(1);
        using var second = new Resource(2);
        trace = trace * 10 + 3;
        if (fail)
            throw new InvalidOperationException();
    }

    public static int Run()
    {
        trace = 0;
        Use(false);
        try
        {
            Use(true);
        }
        catch (InvalidOperationException)
        {
            return trace;
        }
        return -1;
    }
}
