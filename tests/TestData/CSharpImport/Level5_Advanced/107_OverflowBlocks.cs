public static class OverflowBlocks
{
    public static int Increment(int value, bool trap)
    {
        if (trap)
        {
            checked { return value + 1; }
        }
        unchecked { return value + 1; }
    }
}
