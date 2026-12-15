using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

public sealed class Net001NonUnicastStorm : IRule
{
    public string Id => "NET-001";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        var items = new List<EvidenceItem>();
        var adapters = new List<string>();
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
        return items.Count == 0 ? null : new Finding(Id,
            $"Non-unicast storm on {string.Join(", ", adapters)}", FindingKind.Cause, 3, items);
    }
}
