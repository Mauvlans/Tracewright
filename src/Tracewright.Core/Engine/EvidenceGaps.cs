using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;
using Tracewright.Core.Rules;

namespace Tracewright.Core.Engine;

/// <summary>Evidence the playbook needed but didn't get. Any gap turns a would-be "healthy" into "inconclusive".</summary>
public static class EvidenceGaps
{
    public static IReadOnlyList<string> Find(Playbook p, IReadOnlyList<CounterSeries> counters, InventorySnapshot inv)
    {
        var gaps = new List<string>();
        foreach (var spec in p.Counters)
            if (!counters.Any(c => c.Name == spec.Path && c.Samples > 0))
                gaps.Add($"counter missing: {spec.Path}");
        if (p.Counters.Any(c => c.PerInstance == "adapter"))
            foreach (var a in inv.Adapters.Where(a => a.Up && a.Physical))
            {
                var instance = PerfMonInstanceName.Normalize(a.Description);
                if (!counters.Any(c => c.Name == CounterNames.NonUnicast &&
                        string.Equals(c.Instance, instance, StringComparison.OrdinalIgnoreCase)))
                    gaps.Add($"no counters for adapter {a.Name} ({a.Description})");
            }
        foreach (var (section, reason) in inv.Unavailable)
            gaps.Add($"inventory {section} unavailable: {reason}");
        return gaps;
    }
}
