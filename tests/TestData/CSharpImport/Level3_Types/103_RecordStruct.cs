namespace RecordValues
{
    public readonly record struct Point(int X, int Y);

    public record struct Bounds
    {
        public Point Start { get; set; }
        public Point End { get; set; }
    }
}
