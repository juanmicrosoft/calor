public class EventProbe
{
    private int trace;
    public event System.Action Changed
    {
        add { trace = trace * 10 + 3; }
        remove { trace = trace * 10 + 4; }
    }

    private EventProbe Receiver() { trace = trace * 10 + 1; return this; }
    private void Handle() { }
    private System.Action Handler() { trace = trace * 10 + 2; return Handle; }

    public static int Run()
    {
        var probe = new EventProbe();
        probe.Receiver().Changed += probe.Handler();
        probe.Receiver().Changed -= probe.Handler();
        return probe.trace;
    }
}
