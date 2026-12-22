using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

public sealed class Net001NonUnicastStorm : IRule
{
    public string Id => "NET-001";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        var items = new List<EvidenceItem>();
        var adapters = new List<string>();
        var perfMonStormPps = 0.0;
        foreach (var adapter in e.Inventory.Adapters.Where(a => a.Up && a.Physical))
        {
            var instance = PerfMonInstanceName.Normalize(adapter.Description);
            var nonUnicast = e.Counters.FirstOrDefault(c => c.Name == CounterNames.NonUnicast &&
                string.Equals(c.Instance, instance, StringComparison.OrdinalIgnoreCase) &&
                c.Samples > 0 && double.IsFinite(c.Avg) && c.Avg >= 0);
            if (nonUnicast is null) continue;
            var unicast = e.Counters.FirstOrDefault(c => c.Name == CounterNames.Unicast &&
                string.Equals(c.Instance, instance, StringComparison.OrdinalIgnoreCase) &&
                c.Samples > 0 && double.IsFinite(c.Avg) && c.Avg >= 0);
            var highRate = nonUnicast.Avg > t.Net001.NonUnicastPps;
            var highRatio = nonUnicast.Avg > 300 && unicast is not null &&
                (unicast.Avg == 0 || nonUnicast.Avg / unicast.Avg > t.Net001.RatioToUnicast);
            if (!highRate && !highRatio) continue;

            var source = $"PerfMon: {adapter.Name} ({adapter.Description})";
            adapters.Add(adapter.Name);
            perfMonStormPps += nonUnicast.Avg;
            items.Add(new EvidenceItem(CounterNames.NonUnicast, nonUnicast.Avg,
                highRate ? t.Net001.NonUnicastPps : 300, source));
            if (!highRate && unicast is not null)
            {
                // Keep evidence JSON finite even when unicast is zero (an unbounded ratio).
                items.Add(unicast.Avg == 0
                    ? new EvidenceItem(CounterNames.Unicast + " (zero; ratio unbounded)", 0, 0, source)
                    : new EvidenceItem("Non-Unicast/Unicast ratio", nonUnicast.Avg / unicast.Avg,
                        t.Net001.RatioToUnicast, source));
            }
        }
        var packets = e.Trace?.Packets;
        if (items.Count == 0)
        {
            // No counter evidence (e.g. tw analyze on an external capture): the packet trace alone can show the storm.
            if (packets is null || packets.NonUnicastPps <= t.Net001.NonUnicastPps) return null;
            items.Add(new EvidenceItem("Non-unicast packets/sec (packet trace)", packets.NonUnicastPps, t.Net001.NonUnicastPps, "Trace: " + packets.Method));
        }
        var where = adapters.Count > 0 ? $" on {string.Join(", ", adapters)}" : "";
        var title = $"Non-unicast storm{where}";
        // The trace may only name a sender if it actually saw the storm PerfMon measured. On a Wi-Fi laptop pktmon saw
        // 0 of 11 pkt/s; a share of almost nothing must not become "the storm is from X".
        var traceSawIt = perfMonStormPps <= 0 || packets is null || packets.NonUnicastPps >= perfMonStormPps * t.Net001.TraceCoveragePercent / 100;
        if (packets is { Sources.Count: > 0 } && !traceSawIt)
            items.Add(new EvidenceItem("Non-unicast packets/sec the packet trace captured (too few to name a sender)", packets.NonUnicastPps,
                Math.Round(perfMonStormPps * t.Net001.TraceCoveragePercent / 100, 1), "Trace: " + packets.Method));
        else if (packets is { Sources.Count: > 0 })
        {
            foreach (var s in packets.Sources.Take(3).Where(s => s.SharePercent >= 1))
                items.Add(new EvidenceItem($"Non-unicast share from {s.Source} ({s.Protocol}, {s.Pps:0} pkt/s captured)", s.SharePercent,
                    t.Net001.TopSourceSharePercent, "Trace: " + packets.Method));
            var top = packets.Sources[0];
            if (top.SharePercent >= t.Net001.TopSourceSharePercent) title += $" from {top.Source} ({top.Protocol})";
        }
        return new Finding(Id, title, FindingKind.Cause, 3, items);
    }
}
