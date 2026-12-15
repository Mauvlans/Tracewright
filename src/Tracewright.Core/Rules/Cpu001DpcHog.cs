using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

/// <summary>Spec §5.6 "DPC/ISR": per CPU, % DPC Time + % Interrupt Time above threshold.</summary>
public sealed class Cpu001DpcHog : IRule
{
    public string Id => "CPU-001";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        static bool Valid(CounterSeries c) => !c.Instance.EndsWith("_Total", StringComparison.OrdinalIgnoreCase) &&
            c.Samples > 0 && double.IsFinite(c.Avg);
        var isr = e.Counters.Where(c => c.Name == CounterNames.Isr && Valid(c))
            .GroupBy(c => c.Instance).ToDictionary(g => g.Key, g => g.Max(c => c.Avg));
        var worst = e.Counters.Where(c => c.Name == CounterNames.Dpc && Valid(c))
            .Select(c => (Cpu: c.Instance, Dpc: c.Avg, Isr: isr.GetValueOrDefault(c.Instance)))
            .Where(x => x.Dpc + x.Isr > t.Cpu001.DpcPercent)
            .OrderByDescending(x => x.Dpc + x.Isr).FirstOrDefault();
        // Spec §5.6: "single driver DPC/ISR > X% on any CPU": the trace names the driver.
        var drivers = e.Trace?.DpcIsr?.Drivers.Where(d => d.Module != Trace.DpcIsrAggregator.Unknown).ToArray() ?? [];
        var hog = drivers.Where(d => d.WorstCpuPercent > t.Cpu001.DpcPercent).MaxBy(d => d.WorstCpuPercent);
        if (worst.Cpu is null && hog is null) return null;
        var items = new List<EvidenceItem>();
        if (worst.Cpu is not null)
        {
            var source = $"PerfMon: CPU {worst.Cpu}";
            items.Add(new(CounterNames.Dpc, worst.Dpc, t.Cpu001.DpcPercent, source));
            if (worst.Isr > 0) items.Add(new(CounterNames.Isr, worst.Isr, t.Cpu001.DpcPercent, source));
        }
        foreach (var d in drivers.Take(3))
            items.Add(new($"DPC+ISR time of {d.Module} on CPU {d.WorstCpu} (longest {d.LongestUs:0} µs)", d.WorstCpuPercent,
                t.Cpu001.DpcPercent, "Trace: WPR"));
        var title = worst.Cpu is not null ? $"DPC/ISR hogging on CPU {worst.Cpu}" : $"DPC/ISR hogging on CPU {hog!.WorstCpu}";
        if (hog is not null) title += $" by {hog.Module}";
        return new Finding(Id, title, FindingKind.Cause, 3, items);
    }
}
