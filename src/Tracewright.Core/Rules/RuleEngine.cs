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
        var dpc = findings.Any(f => f.RuleId == "CPU-001");
        var preGate = e.PreGate || e.Uptime < TimeSpan.FromMinutes(t.Gate.Minutes);
        return findings.Where(f => f.RuleId != "NET-005" || !dpc)
            .Select(f => f with
            {
                Kind = f.RuleId == "CPU-001" && storm ? FindingKind.Contributing : f.Kind,
                Confidence = preGate ? Math.Min(f.Confidence, 2) : f.Confidence
            }).ToArray();
    }
}
