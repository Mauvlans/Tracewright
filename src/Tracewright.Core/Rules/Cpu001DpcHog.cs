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
        if (worst.Cpu is null) return null;
        var source = $"PerfMon: CPU {worst.Cpu}";
        List<EvidenceItem> items = [new(CounterNames.Dpc, worst.Dpc, t.Cpu001.DpcPercent, source)];
        if (worst.Isr > 0) items.Add(new(CounterNames.Isr, worst.Isr, t.Cpu001.DpcPercent, source));
        return new Finding(Id, $"DPC/ISR hogging on CPU {worst.Cpu}", FindingKind.Cause, 3, items);
    }
}
