using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

public sealed class Net005Retransmits : IRule
{
    public string Id => "NET-005";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        var retransmits = e.Counters.FirstOrDefault(c => c.Name == CounterNames.Retransmits &&
            c.Samples > 0 && double.IsFinite(c.Avg) && c.Avg > t.Net005.RetransPerSec);
        return retransmits is null ? null : new Finding(Id, "Path/LAN loss likely", FindingKind.Contributing, 3,
            [new EvidenceItem(CounterNames.Retransmits, retransmits.Avg, t.Net005.RetransPerSec, "PerfMon: TCPv4")]);
    }
}
