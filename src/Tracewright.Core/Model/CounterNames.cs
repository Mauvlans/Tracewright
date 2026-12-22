namespace Tracewright.Core.Model;

// CounterSeries.Name is the canonical English playbook path; Instance identifies the expanded series.
public static class CounterNames
{
    public const string NonUnicast = @"\Network Interface(*)\Packets Received Non-Unicast/sec";
    public const string Unicast = @"\Network Interface(*)\Packets Received Unicast/sec";
    public const string Dpc = @"\Processor Information(*)\% DPC Time";
    public const string Isr = @"\Processor Information(*)\% Interrupt Time";
    public const string Retransmits = @"\TCPv4\Segments Retransmitted/sec";
    public const string CpuTotal = @"\Processor Information(_Total)\% Processor Time";
}
