using Tracewright.Core.Collectors;
using Tracewright.Core.Model;
using Tracewright.Core.Rules;

namespace Tracewright.Core.Presentation;

/// <summary>Turns the raw per-instance tick stream into the three live tiles on the Investigation screen.</summary>
public sealed class LiveMetrics(IReadOnlyList<AdapterInfo> adapters)
{
    public const int HistoryLength = 60;
    private readonly HashSet<string> physical = adapters.Where(a => a.Up && a.Physical)
        .Select(a => PerfMonInstanceName.Normalize(a.Description)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> nonUnicast = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> dpc = [], isr = [];
    private readonly List<double> history = [], cpuHistory = [];
    private DateTimeOffset lastSampleAt;

    public double NonUnicastPps => nonUnicast.Count == 0 ? 0 : nonUnicast.Values.Max();
    public double WorstCpuInterruptPercent => dpc.Keys.Union(isr.Keys)
        .Select(k => dpc.GetValueOrDefault(k) + isr.GetValueOrDefault(k)).DefaultIfEmpty(0).Max();
    public double RetransmitsPerSec { get; private set; }
    public IReadOnlyCollection<double> NonUnicastHistory => history;
    /// <summary>Whole-PC CPU busy % (cpu-idle playbook). Includes Tracewright's own work, which the verdict excludes.</summary>
    public double CpuTotalPercent { get; private set; }
    public IReadOnlyCollection<double> CpuHistory => cpuHistory;

    public void Add(SampleTick t)
    {
        if (t.Name == CounterNames.NonUnicast && physical.Contains(t.Instance))
        {
            nonUnicast[t.Instance] = t.Value;
            // One point per sampling instant: every adapter reports with the same timestamp.
            if (history.Count > 0 && t.At == lastSampleAt) history[^1] = NonUnicastPps;
            else history.Add(NonUnicastPps);
            lastSampleAt = t.At;
            if (history.Count > HistoryLength) history.RemoveAt(0);
        }
        else if ((t.Name == CounterNames.Dpc || t.Name == CounterNames.Isr) &&
                 !t.Instance.EndsWith("_Total", StringComparison.OrdinalIgnoreCase))
            (t.Name == CounterNames.Dpc ? dpc : isr)[t.Instance] = t.Value;
        else if (t.Name == CounterNames.Retransmits) RetransmitsPerSec = t.Value;
        else if (t.Name == CounterNames.CpuTotal)
        {
            CpuTotalPercent = t.Value;
            cpuHistory.Add(t.Value);
            if (cpuHistory.Count > HistoryLength) cpuHistory.RemoveAt(0);
        }
    }
}
