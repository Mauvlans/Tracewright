using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

/// <summary>AI workloads competing for this PC: combined CPU or RAM share, or one workload saturating the GPU/NPU.
/// Contributing (not a root cause): heavy AI use slows things down but rarely explains a network symptom alone.</summary>
public sealed class Ai001ResourceContention : IRule
{
    public string Id => "AI-001";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        if (e.Ai is not { Unavailable: null } ai || ai.Workloads.Count == 0) return null;
        var items = new List<EvidenceItem>();
        var names = string.Join(", ", ai.Workloads.Where(w => w.CpuPercent >= 1).Select(w => $"{w.App} {w.CpuPercent:0.#}%"));
        if (ai.TotalCpuPercent > t.Ai001.CpuPercent)
            items.Add(new("AI workloads CPU % (whole machine)", Math.Round(ai.TotalCpuPercent, 1), t.Ai001.CpuPercent, names));
        var memPct = ai.TotalMemoryBytes > 0 ? 100.0 * ai.TotalMemoryUsedBytes / ai.TotalMemoryBytes : 0;
        if (memPct > t.Ai001.MemoryPercent)
            items.Add(new("AI workloads memory % of RAM", Math.Round(memPct, 1), t.Ai001.MemoryPercent,
                string.Join(", ", ai.Workloads.Where(w => w.MemoryBytes > 256L << 20).Select(w => $"{w.App} {w.MemoryBytes / (1024.0 * 1024 * 1024):0.0} GB"))));
        foreach (var w in ai.Workloads.Where(w => w.AcceleratorPercent > t.Ai001.AcceleratorPercent))
            items.Add(new("GPU/NPU busy %", w.AcceleratorPercent, t.Ai001.AcceleratorPercent, w.App));
        return items.Count == 0 ? null : new Finding(Id, $"{ai.Workloads.Count} AI workload(s) using a large share of this PC",
            FindingKind.Contributing, 3, items);
    }
}
