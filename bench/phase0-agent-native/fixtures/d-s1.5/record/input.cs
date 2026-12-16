public record Point(int X, int Y)
{
    public int Sum() => X + Y;
}

public readonly record struct Offset(int X, int Y);

public record struct Position
{
    public int X { get; set; }
}

public static class RecordFixture
{
    private record struct Info(int Scale, int Precision);

    public static int Run()
    {
        var a = new Point(3, 4);
        var b = new Point(3, 4);
        var c = a with { Y = 10 };
        if (!(a == b) || !a.Equals(b) || a.GetHashCode() != b.GetHashCode()) return -1;
        if (a == c || c.X != 3 || c.Y != 10) return -2;
        if (a.ToString() != "Point { X = 3, Y = 4 }") return -3;
        var offset = new Offset(2, 3);
        var position = new Position { X = offset.X };
        var copy = position;
        copy.X = offset.Y;
        if (position.X != 2 || copy.X != 3) return -4;
        var info = new Info(position.X, copy.X);
        if (info.Scale != 2 || info.Precision != 3) return -5;
        return c.X * 1000 + c.Y * 10 + a.Sum();
    }
}
