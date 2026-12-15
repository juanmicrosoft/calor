public static class OverflowFixture
{
    public static int Run()
    {
        int max = int.MaxValue;
        try
        {
            checked { return max + 1; }
        }
        catch (System.OverflowException)
        {
            unchecked { return max + 1 == int.MinValue ? 42 : 0; }
        }
    }
}
