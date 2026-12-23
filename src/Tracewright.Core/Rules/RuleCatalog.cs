namespace Tracewright.Core.Rules;

public static class RuleCatalog
{
    public static RuleEngine CreateEngine() => new([new Net001NonUnicastStorm(), new Cpu001DpcHog(), new Net005Retransmits(), new Ai001ResourceContention(),
        new Net002WfpCalloutCost(), new Net003LwfCost(), new Net004RssOff(), new Idle001BusyProcess(), new Idle002KernelThreads(),
        new Rdp001NetworkBottleneck(), new Rdp002TcpOnly(), new Rdp003HostBusy(), new Rdp004ClientBusy(), new Rdp005Latency()]);
}
