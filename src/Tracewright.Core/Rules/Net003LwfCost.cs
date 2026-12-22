using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

/// <summary>Spec NET-003: an NDIS lightweight filter bound to the adapter is in the hot path with over X% of a CPU.</summary>
public sealed class Net003LwfCost : IRule
{
    public string Id => "NET-003";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        var hogs = DpcBacking.NetworkHogs(e, NetRole.NdisFilter, t.Net003.DpcPercent).ToArray();
        if (hogs.Length == 0) return null;
        var (m, c) = hogs[0];
        return new Finding(Id, $"Network filter {m.Module} ({c.Name}) costs {m.WorstCpuPercent:0.#}% of CPU {m.WorstCpu} on every packet",
            FindingKind.Cause, 3, hogs.Select(h => DpcBacking.Item(h.Module, h.Component, t.Net003.DpcPercent)).ToArray(), m.Module);
    }
}
