public closed record Shape;
public sealed record Disk(int Radius) : Shape;
public sealed record Square(int Side) : Shape;
