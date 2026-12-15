namespace Tracewright.Core.Trace;

/// <summary>One CPU sample (sampled profile, 1 ms) with its kernel stack, top frame first.</summary>
public readonly record struct ProfileSample(int Cpu, bool InDpc, bool InIsr, ulong[] Frames);

/// <param name="InclusivePercentOfDpcIsr">Share of all DPC/ISR samples whose stack contains this module.</param>
/// <param name="WorstCpuPercent">Share of that CPU's samples spent in DPC/ISR with this module on the stack (≈ % of the CPU).</param>
public record StackModule(string Module, long InclusiveSamples, long SelfSamples, double InclusivePercentOfDpcIsr, int WorstCpu,
    double WorstCpuPercent);

/// <summary>Who actually does the work inside DPC/ISR: Windows dispatchers (ndis, ExecutionContext) own the routines, so
/// time is attributed to every module on the sampled stack (inclusive), which reaches the miniport, LWF or WFP callout.</summary>
public record DpcStackDigest(long TotalSamples, long DpcIsrSamples, IReadOnlyList<StackModule> Modules, IReadOnlyList<string> Notes);

public static class DpcStackAggregator
{
    public const int MaxModules = 15;

    public static DpcStackDigest Aggregate(IEnumerable<ProfileSample> samples, IEnumerable<KernelModule> modules)
    {
        var mods = modules.Where(m => m.Size > 0).OrderBy(m => m.Base).ToArray();
        var bases = mods.Select(m => m.Base).ToArray();
        var names = mods.Select(m => FileName(m.Name)).ToArray();
        long total = 0, inDpcIsr = 0, noStack = 0;
        var perCpuTotal = new Dictionary<int, long>();
        var incl = new Dictionary<string, Dictionary<int, long>>(StringComparer.Ordinal);
        var self = new Dictionary<string, long>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in samples)
        {
            total++;
            perCpuTotal[s.Cpu] = perCpuTotal.GetValueOrDefault(s.Cpu) + 1;
            if (!s.InDpc && !s.InIsr) continue;
            inDpcIsr++;
            if (s.Frames.Length == 0) { noStack++; continue; }
            seen.Clear();
            for (var i = 0; i < s.Frames.Length; i++)
            {
                var m = Resolve(mods, bases, names, s.Frames[i]);
                if (m is null) continue;
                if (seen.Count == 0) self[m] = self.GetValueOrDefault(m) + 1; // first resolvable frame = where the CPU was
                if (!seen.Add(m)) continue;
                if (!incl.TryGetValue(m, out var byCpu)) incl[m] = byCpu = [];
                byCpu[s.Cpu] = byCpu.GetValueOrDefault(s.Cpu) + 1;
            }
        }
        var list = incl.Select(kv =>
            {
                var sum = kv.Value.Values.Sum();
                var worst = kv.Value.Select(c => (Cpu: c.Key, Pct: 100.0 * c.Value / Math.Max(1, perCpuTotal.GetValueOrDefault(c.Key))))
                    .OrderByDescending(c => c.Pct).ThenBy(c => c.Cpu).First();
                return new StackModule(kv.Key, sum, self.GetValueOrDefault(kv.Key), Math.Round(100.0 * sum / Math.Max(1, inDpcIsr), 1),
                    worst.Cpu, Math.Round(worst.Pct, 2));
            })
            .OrderByDescending(m => m.InclusiveSamples).ThenBy(m => m.Module, StringComparer.Ordinal).Take(MaxModules).ToArray();
        var notes = new List<string>();
        if (inDpcIsr > 0 && noStack * 10 > inDpcIsr) notes.Add($"{noStack} of {inDpcIsr} DPC/ISR samples had no stack.");
        return new DpcStackDigest(total, inDpcIsr, list, notes);
    }

    private static string? Resolve(KernelModule[] mods, ulong[] bases, string[] names, ulong addr)
    {
        var i = Array.BinarySearch(bases, addr);
        if (i < 0) i = ~i - 1;
        return i >= 0 && addr - mods[i].Base < mods[i].Size ? names[i] : null;
    }

    private static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..].ToLowerInvariant();
}
