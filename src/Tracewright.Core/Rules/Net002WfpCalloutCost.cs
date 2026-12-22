using Tracewright.Core.Model;

namespace Tracewright.Core.Rules;

/// <summary>Spec NET-002: a WFP callout driver (firewall, VPN, EDR network add-on) costs over X% of a CPU in network
/// interrupt time. Callout drivers are found by their import of fwpkclnt.sys, not by a vendor list.</summary>
public sealed class Net002WfpCalloutCost : IRule
{
    public string Id => "NET-002";

    public Finding? Evaluate(Evidence e, RuleThresholds t)
    {
        var hogs = DpcBacking.NetworkHogs(e, NetRole.WfpCallout, t.Net002.DpcPercent).ToArray();
        if (hogs.Length == 0) return null;
        var (m, c) = hogs[0];
        return new Finding(Id, $"Network add-on {m.Module} ({c.Name}) costs {m.WorstCpuPercent:0.#}% of CPU {m.WorstCpu} inspecting traffic",
            FindingKind.Cause, 3, hogs.Select(h => DpcBacking.Item(h.Module, h.Component, t.Net002.DpcPercent)).ToArray(), m.Module);
    }
}
