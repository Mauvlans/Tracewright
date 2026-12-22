using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

/// <summary>Spec NET-004 (RSS part): receive-side scaling is off (or one queue) on an active physical adapter of a
/// multi-core PC, and PerfMon shows one CPU carrying the interrupt load. Contributing: it concentrates the cost rather
/// than creating it.</summary>
public sealed class Net004RssOff : IRule
{
    public string Id => "NET-004";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        var peak = DpcBacking.CounterPeak(e);
        if (double.IsNaN(peak) || peak <= t.Net004.DpcPercent) return null;
        var cpus = e.Counters.Where(c => c.Name == CounterNames.Dpc && !c.Instance.EndsWith("_Total", StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Instance).Distinct().Count();
        if (cpus < t.Net004.MinCpus) return null;
        var off = e.Inventory.Adapters.Where(a => a.Up && a.Physical && (a.RssEnabled == false || a.RssQueues == 1)).ToArray();
        if (off.Length == 0) return null;
        var items = off.Select(a => new EvidenceItem($"RSS on {a.Name} ({a.Description}): " +
                (a.RssEnabled == false ? "disabled" : "1 receive queue"), a.RssQueues ?? 0, 2, "Get-NetAdapterRss"))
            .Append(new EvidenceItem("Busiest CPU DPC+ISR %", Math.Round(peak, 2), t.Net004.DpcPercent, "PerfMon")).ToArray();
        return new Finding(Id, $"Receive-side scaling is off on {string.Join(", ", off.Select(a => a.Name))}: network work lands on one CPU",
            FindingKind.Contributing, 3, items, off[0].Name);
    }
}
