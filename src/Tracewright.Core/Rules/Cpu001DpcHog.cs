using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

/// <summary>Spec §5.6 "DPC/ISR": per CPU, % DPC Time + % Interrupt Time above threshold.</summary>
public sealed class Cpu001DpcHog : IRule
{
    /// <summary>Found on the lab VM (Windows 11 24H2): a 5000 pkt/s storm's DPC time landed in ExecutionContext.sys and
    /// the ISR time in ndis.sys, not in the NIC driver: NDIS owns the routines and calls the miniport.</summary>
    public static readonly IReadOnlySet<string> Dispatchers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "ndis.sys", "executioncontext.sys", "ntoskrnl.exe", "ntkrnlmp_hotpatch.exe", "hal.dll", "wdf01000.sys", "storport.sys", "acpi.sys",
          // Tracewright's own packet capture drivers: their cost is the observer effect, never the user's problem.
          "ndiscap.sys", "pktmon.sys" };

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
        // Windows dispatchers own the DPC/ISR routine but run other drivers' work (miniports, filters, WFP callouts).
        // Without stacks they are not the culprit, so they are never named as the hog.
        var hog = drivers.Where(d => d.WorstCpuPercent > t.Cpu001.DpcPercent && !Dispatchers.Contains(d.Module)).MaxBy(d => d.WorstCpuPercent);
        // Measurement backing: when PerfMon measured DPC/ISR per CPU, a trace can only name *who*, never overrule *how much*.
        var counterPeak = e.Counters.Where(c => c.Name == CounterNames.Dpc && Valid(c))
            .Select(c => c.Avg + isr.GetValueOrDefault(c.Instance)).DefaultIfEmpty(double.NaN).Max();
        var traceMayFire = double.IsNaN(counterPeak) || counterPeak > t.Cpu001.DpcPercent;
        if (!traceMayFire) { drivers = []; }
        var anyOver = drivers.FirstOrDefault(d => d.WorstCpuPercent > t.Cpu001.DpcPercent);
        // With stacks: the hog is the non-Windows-dispatch module doing the most work itself (self samples), among those
        // whose inclusive DPC/ISR time on one CPU is over the threshold. Stacks beat routine ownership.
        var stacks = e.Trace?.DpcStacks;
        var stackHog = !traceMayFire ? null : stacks?.Modules.Where(m => !Dispatchers.Contains(m.Module) && m.WorstCpuPercent > t.Cpu001.DpcPercent)
            .OrderByDescending(m => m.SelfSamples).ThenByDescending(m => m.WorstCpuPercent).FirstOrDefault();
        if (worst.Cpu is null && anyOver is null && stackHog is null) return null;
        var items = new List<EvidenceItem>();
        if (worst.Cpu is not null)
        {
            var source = $"PerfMon: CPU {worst.Cpu}";
            items.Add(new(CounterNames.Dpc, worst.Dpc, t.Cpu001.DpcPercent, source));
            if (worst.Isr > 0) items.Add(new(CounterNames.Isr, worst.Isr, t.Cpu001.DpcPercent, source));
        }
        foreach (var m in stacks?.Modules.Where(m => !Dispatchers.Contains(m.Module)).Take(3) ?? [])
            items.Add(new($"DPC/ISR time with {m.Module} on the stack, CPU {m.WorstCpu} ({m.SelfSamples} of {stacks!.DpcIsrSamples} samples in {m.Module} itself)",
                m.WorstCpuPercent, t.Cpu001.DpcPercent, "Trace: WPR sampled stacks"));
        foreach (var d in drivers.Take(3))
            items.Add(new($"DPC+ISR time of {d.Module} on CPU {d.WorstCpu} (longest {d.LongestUs:0} µs)", d.WorstCpuPercent,
                t.Cpu001.DpcPercent, "Trace: WPR"));
        var title = worst.Cpu is not null ? $"DPC/ISR hogging on CPU {worst.Cpu}"
            : $"DPC/ISR hogging on CPU {stackHog?.WorstCpu ?? (hog ?? anyOver)!.WorstCpu}";
        if (stackHog is not null) title += $" by {stackHog.Module}";
        else if (hog is not null) title += $" by {hog.Module}";
        else if (anyOver is { } disp)
            title += $" in Windows network/driver dispatch ({disp.Module}); the driver underneath needs a stack trace";
        return new Finding(Id, title, FindingKind.Cause, 3, items, stackHog?.Module ?? hog?.Module);
    }
}
