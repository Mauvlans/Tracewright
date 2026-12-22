using Tracewright.Core.Model;
using Tracewright.Core.Trace;

namespace Tracewright.Core.Rules;

/// <summary>Shared measurement backing for driver rules: PerfMon's busiest CPU (DPC+ISR) is the authority on *how much*;
/// trace stacks only say *who*. A trace can never fire a driver rule when PerfMon measured every CPU under its threshold.</summary>
public static class DpcBacking
{
    public static double CounterPeak(Evidence e)
    {
        static bool Valid(CounterSeries c) => !c.Instance.EndsWith("_Total", StringComparison.OrdinalIgnoreCase) && c.Samples > 0 && double.IsFinite(c.Avg);
        var isr = e.Counters.Where(c => c.Name == CounterNames.Isr && Valid(c)).GroupBy(c => c.Instance).ToDictionary(g => g.Key, g => g.Max(c => c.Avg));
        return e.Counters.Where(c => c.Name == CounterNames.Dpc && Valid(c)).Select(c => c.Avg + isr.GetValueOrDefault(c.Instance))
            .DefaultIfEmpty(double.NaN).Max();
    }

    public static bool TraceMayFire(Evidence e, double threshold)
    {
        var peak = CounterPeak(e);
        return double.IsNaN(peak) || peak > threshold;
    }

    /// <summary>Stack modules with a network role over the threshold, busiest first.</summary>
    public static IEnumerable<(StackModule Module, NetworkComponent Component)> NetworkHogs(Evidence e, NetRole role, double threshold)
    {
        if (e.Trace?.DpcStacks is not { } st || e.Inventory.Network is not { } net || !TraceMayFire(e, threshold)) return [];
        var byFile = net.Where(c => c.Role == role).ToDictionary(c => c.DriverFile, StringComparer.OrdinalIgnoreCase);
        return st.Modules.Where(m => m.WorstCpuPercent > threshold && byFile.ContainsKey(m.Module))
            .Select(m => (m, byFile[m.Module])).OrderByDescending(x => x.m.WorstCpuPercent).ToArray();
    }

    public static EvidenceItem Item(StackModule m, NetworkComponent c, double threshold) =>
        new($"DPC/ISR time with {m.Module} ({c.Name}) on the stack, CPU {m.WorstCpu}", m.WorstCpuPercent, threshold, "Trace: WPR sampled stacks");
}
