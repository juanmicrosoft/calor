[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
public struct Slot
{
    [System.Runtime.InteropServices.FieldOffset(0)]
    public safe int Value;

    public int Next() => unsafe(Value + 1);
}
