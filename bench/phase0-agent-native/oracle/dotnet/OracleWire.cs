// oracle-wire/1 adapter side for .NET arms (#1830). Harness-owned; compiled into
// each task's fixed adapter, never into the agent's workspace. See ../WIRE.md.
//
// The adapter maps each call onto the task's pinned public surface and reports
// what it returned. It holds no expected value: the runner compares.
using System.Reflection;
using System.Text;

internal sealed class OracleVoid
{
    public static readonly OracleVoid Value = new();
}

internal static class OracleWire
{
    private static readonly byte[] Record = Encoding.ASCII.GetBytes("\u001eoracle-wire/1 ");

    public static int Serve(Func<string, object?[], object?> dispatch)
    {
        var input = new BufferedStream(Console.OpenStandardInput());
        var output = Console.OpenStandardOutput();
        // Output written by the code under test goes to stderr, not the protocol.
        Console.SetOut(Console.Error);

        if (ReadLine(input) != "oracle-wire/1")
        {
            return 2;
        }
        while (true)
        {
            var line = ReadLine(input);
            if (line == "end")
            {
                return 0;
            }
            var parts = line?.Split(' ');
            if (parts is not { Length: 3 } || parts[0] != "call" || !int.TryParse(parts[2], out var argc) || argc < 0)
            {
                return 2;
            }
            var args = new object?[argc];
            for (var i = 0; i < argc; i++)
            {
                args[i] = ReadValue(input);
            }

            var reply = new MemoryStream();
            reply.Write(Record);
            try
            {
                var body = new MemoryStream();
                WriteValue(body, dispatch(parts[1], args));
                reply.Write(Encoding.ASCII.GetBytes("ok\n"));
                reply.Write(body.ToArray());
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException { InnerException: { } e } ? e : ex;
                var message = Encoding.UTF8.GetBytes(inner.GetType().FullName + ": " + inner.Message);
                reply.Write(Encoding.ASCII.GetBytes($"err {message.Length}\n"));
                reply.Write(message);
                reply.WriteByte((byte)'\n');
            }
            output.Write(reply.ToArray());
            output.Flush();
        }
    }

    public static object Void(Action action)
    {
        action();
        return OracleVoid.Value;
    }

    public static string Str(object? value) => value as string ?? throw new ArgumentException("expected a string argument");

    public static string? NullableStr(object? value) => value is null ? null : Str(value);

    public static List<string> StrList(object? value) => value as List<string> ?? throw new ArgumentException("expected a list argument");

    public static int Int(object? value) => value is long n ? checked((int)n) : throw new ArgumentException("expected an integer argument");

    private static string? ReadLine(Stream input)
    {
        var bytes = new List<byte>();
        while (true)
        {
            var b = input.ReadByte();
            if (b < 0)
            {
                return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
            }
            if (b == '\n')
            {
                return Encoding.ASCII.GetString(bytes.ToArray());
            }
            bytes.Add((byte)b);
        }
    }

    private static object? ReadValue(Stream input)
    {
        var header = ReadLine(input) ?? throw new EndOfStreamException();
        var space = header.IndexOf(' ');
        var kind = space < 0 ? header : header[..space];
        var arg = space < 0 ? "" : header[(space + 1)..];
        switch (kind)
        {
            case "s":
                var length = int.Parse(arg);
                var data = new byte[length + 1];
                input.ReadExactly(data);
                return Encoding.UTF8.GetString(data, 0, length);
            case "i":
                return long.Parse(arg);
            case "b":
                return arg == "1";
            case "n":
                return null;
            case "l":
                var count = int.Parse(arg);
                var list = new List<string>(count);
                for (var i = 0; i < count; i++)
                {
                    list.Add(ReadValue(input) as string ?? throw new InvalidDataException("list items are strings"));
                }
                return list;
            default:
                throw new InvalidDataException("unknown value header " + header);
        }
    }

    private static void WriteValue(Stream output, object? value)
    {
        switch (value)
        {
            case null:
                output.Write(Encoding.ASCII.GetBytes("n\n"));
                break;
            case OracleVoid:
                output.Write(Encoding.ASCII.GetBytes("v\n"));
                break;
            case string s:
                var data = Encoding.UTF8.GetBytes(s);
                output.Write(Encoding.ASCII.GetBytes($"s {data.Length}\n"));
                output.Write(data);
                output.WriteByte((byte)'\n');
                break;
            case bool b:
                output.Write(Encoding.ASCII.GetBytes(b ? "b 1\n" : "b 0\n"));
                break;
            case int or long:
                output.Write(Encoding.ASCII.GetBytes($"i {Convert.ToInt64(value)}\n"));
                break;
            case IEnumerable<string> items:
                var copy = items.ToList();
                output.Write(Encoding.ASCII.GetBytes($"l {copy.Count}\n"));
                foreach (var item in copy)
                {
                    WriteValue(output, item);
                }
                break;
            default:
                throw new InvalidOperationException("unsupported return type " + value.GetType().FullName);
        }
    }
}
