using System.IO;

public class BufferSize
{
    public long Measure()
    {
        using var stream = new MemoryStream();
        stream.WriteByte(42);
        return stream.Length;
    }
}
