using Tracewright.Core.Model;
using Tracewright.Core.Playbooks;

namespace Tracewright.Core.Rules;

public sealed class RuleEngine(IEnumerable<IRule> rules)
{
    private readonly IReadOnlyDictionary<string, IRule> rulesById = rules.ToDictionary(r => r.Id, StringComparer.Ordinal);

    public IReadOnlyList<Finding> Run(Evidence e, Playbook p, RuleThresholds t)
    {
        // NET-001 is a global prerequisite; otherwise retain the playbook's requested order.
        var selected = p.Rules.Distinct(StringComparer.Ordinal)
            .OrderBy(id => id == "NET-001" ? 0 : 1)
            .Select(id => rulesById.TryGetValue(id, out var rule) ? rule :
                throw new InvalidOperationException($"Playbook '{p.Id}' references unknown rule '{id}'."))
            .ToArray();
        var findings = selected.Select(rule => rule.Evaluate(e, t)).OfType<Finding>().ToArray();
        var storm = findings.Any(f => f.RuleId == "NET-001");
        var dpc = findings.Any(f => f.RuleId is "CPU-001" or "NET-002" or "NET-003");
        var preGate = e.PreGate || e.Uptime < TimeSpan.FromMinutes(t.Gate.Minutes);
        // A busy process (IDLE-001) drives kernel work too (a full antivirus scan raised System to 0.3 cores on the lab VM).
        // Without a named driver, IDLE-002 is then a side effect, not a second root cause.
        var busyProcess = findings.Any(f => f is { RuleId: "IDLE-001", Kind: FindingKind.Cause });
        // A struggling remote session explains interrupt load from its own traffic (lab VM: CPU 0 at 10.8% DPC+ISR while
        // streaming the screen at 98% CPU). An unnamed CPU-001 is then contributing.
        var remoteCause = findings.Any(f => f.RuleId.StartsWith("RDP-", StringComparison.Ordinal) && f.Kind == FindingKind.Cause);
        // The specific network-driver rule beats the generic CPU-001 when both name the same driver.
        var specific = findings.Where(f => f.RuleId is "NET-002" or "NET-003" && f.Subject is not null)
            .Select(f => f.Subject!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return findings.Where(f => f.RuleId != "NET-005" || !dpc)
            // A generic CPU-001 (no driver named, or the same driver) is explained by the specific network-driver finding.
            .Where(f => !(f.RuleId == "CPU-001" && specific.Count > 0 && (f.Subject is null || specific.Contains(f.Subject))))
            .Select(f => f with
            {
                // Origin-case ordering: with a storm, driver/offload findings are capped at contributing.
                Kind = (storm && f.RuleId is "CPU-001" or "NET-002" or "NET-003" or "NET-004") ||
                       (busyProcess && f is { RuleId: "IDLE-002", Subject: null }) ||
                       (remoteCause && f is { RuleId: "CPU-001", Subject: null }) ? FindingKind.Contributing : f.Kind,
                Confidence = preGate ? Math.Min(f.Confidence, 2) : f.Confidence
            }).ToArray();
    }
}
