namespace Tracewright.Core.Trace;

public enum DpcIsrKind { Dpc, Isr }

/// <summary>One completed DPC or ISR from the kernel trace: which CPU, the routine address, how long it ran.</summary>
public readonly record struct DpcIsrEvent(DpcIsrKind Kind, int Cpu, ulong Routine, double DurationUs);

/// <summary>A loaded kernel image (from ImageLoad/ImageDCStart).</summary>
public record KernelModule(string Name, ulong Base, ulong Size);

/// <param name="WorstCpuPercent">Share of the busiest CPU's time this driver spent in DPC+ISR (what CPU-001 judges).</param>
/// <param name="MachinePercent">Share of all CPUs' time.</param>
public record DriverTime(string Module, double DpcMs, double IsrMs, long Count, int WorstCpu, double WorstCpuPercent,
    double MachinePercent, double LongestUs);

public record DpcIsrDigest(double WindowSeconds, int LogicalCpus, double TotalDpcIsrPercentWorstCpu,
    IReadOnlyList<DriverTime> Drivers, IReadOnlyList<string> Notes);

public static class DpcIsrAggregator
{
    public const string Unknown = "unknown";
    public const int MaxDrivers = 10;

    public static DpcIsrDigest Aggregate(IEnumerable<DpcIsrEvent> events, IEnumerable<KernelModule> modules, double windowSeconds, int logicalCpus)
    {
        var mods = modules.Where(m => m.Size > 0).OrderBy(m => m.Base).ToArray();
        var bases = mods.Select(m => m.Base).ToArray();
        var windowMs = Math.Max(windowSeconds, 0.001) * 1000;
        var cpus = Math.Max(logicalCpus, 1);
        var acc = new Dictionary<string, Acc>(StringComparer.Ordinal);
        var perCpuTotal = new Dictionary<int, double>();
        long unknown = 0;
        foreach (var e in events)
        {
            var name = Resolve(mods, bases, e.Routine);
            if (name is null) { name = Unknown; unknown++; }
            if (!acc.TryGetValue(name, out var a)) acc[name] = a = new Acc();
            var ms = e.DurationUs / 1000;
            if (e.Kind == DpcIsrKind.Dpc) a.Dpc += ms; else a.Isr += ms;
            a.Count++;
            a.Longest = Math.Max(a.Longest, e.DurationUs);
            a.PerCpu[e.Cpu] = a.PerCpu.GetValueOrDefault(e.Cpu) + ms;
            perCpuTotal[e.Cpu] = perCpuTotal.GetValueOrDefault(e.Cpu) + ms;
        }
        var drivers = acc.Select(kv =>
            {
                var worst = kv.Value.PerCpu.OrderByDescending(c => c.Value).ThenBy(c => c.Key).First();
                return new DriverTime(kv.Key, Math.Round(kv.Value.Dpc, 1), Math.Round(kv.Value.Isr, 1), kv.Value.Count, worst.Key,
                    Math.Round(100 * worst.Value / windowMs, 2), Math.Round(100 * (kv.Value.Dpc + kv.Value.Isr) / (windowMs * cpus), 2),
                    Math.Round(kv.Value.Longest, 1));
            })
            .OrderByDescending(d => d.WorstCpuPercent).ThenBy(d => d.Module, StringComparer.Ordinal).Take(MaxDrivers).ToArray();
        var notes = new List<string>();
        if (unknown > 0) notes.Add($"{unknown} DPC/ISR events ran outside any known kernel module (module list incomplete).");
        var worstTotal = perCpuTotal.Count == 0 ? 0 : Math.Round(100 * perCpuTotal.Values.Max() / windowMs, 2);
        return new DpcIsrDigest(windowSeconds, cpus, worstTotal, drivers, notes);
    }

    private static string? Resolve(KernelModule[] mods, ulong[] bases, ulong addr)
    {
        var i = Array.BinarySearch(bases, addr);
        if (i < 0) i = ~i - 1;
        if (i < 0) return null;
        var m = mods[i];
        return addr - m.Base < m.Size ? FileName(m.Name) : null;
    }

    private static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..].ToLowerInvariant();

    private sealed class Acc
    {
        public double Dpc, Isr, Longest;
        public long Count;
        public readonly Dictionary<int, double> PerCpu = [];
    }
}
