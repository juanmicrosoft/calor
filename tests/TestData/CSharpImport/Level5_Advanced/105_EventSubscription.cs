public class Publisher
{
    public event System.Action? ItemAdded;

    public void Wire(System.Action handler)
    {
        ItemAdded += handler;
    }

    public static void Unwire(Publisher parent, System.Action handler)
    {
        parent.ItemAdded -= handler;
    }
}
