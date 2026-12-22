using Tracewright.Core.Model;

namespace Tracewright.Core.Fixes;

public enum VerifyVerdict { Fixed, Improved, NoChange, Worse }

public record MetricChange(string RuleId, string Metric, double Before, double? After, double Threshold);

public record VerifyResult(VerifyVerdict Verdict, IReadOnlyList<MetricChange> Changes, string Summary);

/// <summary>Gate + before/after. The origin-case lesson: a fix is never declared before the machine has been up 15
/// minutes AND 15 minutes have passed since the fix (storms and driver back-off take time to show).</summary>
public static class Verifier
{
    public static string? GateBlock(TimeSpan uptime, DateTimeOffset fixAppliedAt, DateTimeOffset now, double gateMinutes)
    {
        var sinceFix = now - fixAppliedAt;
        if (uptime < TimeSpan.FromMinutes(gateMinutes))
            return $"Wait until the PC has been up {gateMinutes:0} minutes ({(TimeSpan.FromMinutes(gateMinutes) - uptime).TotalMinutes:0} min to go).";
        if (sinceFix < TimeSpan.FromMinutes(gateMinutes))
            return $"Wait {gateMinutes:0} minutes after the fix before verifying ({(TimeSpan.FromMinutes(gateMinutes) - sinceFix).TotalMinutes:0} min to go).";
        return null;
    }

    /// <summary>Compares the first evidence item (the metric that tripped the rule) of each original finding with the
    /// same rule on the re-run. A rule that no longer fires is "fixed"; otherwise ±20% decides improved/no change/worse.</summary>
    public static VerifyResult Compare(IReadOnlyList<Finding> before, IReadOnlyList<Finding> after)
    {
        var targets = before.Where(f => f.Kind != FindingKind.RuledOut && f.Evidence.Count > 0).ToArray();
        if (targets.Length == 0) return new(VerifyVerdict.NoChange, [], "There was nothing to verify: the original run had no findings.");
        var changes = targets.Select(b =>
        {
            var m = b.Evidence[0];
            var a = after.FirstOrDefault(x => x.RuleId == b.RuleId)?.Evidence.FirstOrDefault(i => i.Metric == m.Metric);
            return new MetricChange(b.RuleId, m.Metric, m.Value, a?.Value, m.Threshold);
        }).ToArray();
        static VerifyVerdict One(MetricChange c) =>
            c.After is not { } a ? VerifyVerdict.Fixed
            : c.Before <= 0 ? (a > 0 ? VerifyVerdict.Worse : VerifyVerdict.NoChange)
            : ((a - c.Before) / c.Before) switch
            {
                <= -0.2 => VerifyVerdict.Improved,
                >= 0.2 => VerifyVerdict.Worse,
                _ => VerifyVerdict.NoChange,
            };
        var verdicts = changes.Select(One).ToArray();
        var verdict = verdicts.Contains(VerifyVerdict.Worse) ? VerifyVerdict.Worse
            : verdicts.All(v => v == VerifyVerdict.Fixed) ? VerifyVerdict.Fixed
            : verdicts.Any(v => v is VerifyVerdict.Fixed or VerifyVerdict.Improved) ? VerifyVerdict.Improved
            : VerifyVerdict.NoChange;
        var summary = verdict switch
        {
            VerifyVerdict.Fixed => "Fixed: the problem no longer shows up.",
            VerifyVerdict.Improved => "Improved, but not gone.",
            VerifyVerdict.Worse => "Worse after the change. Revert it.",
            _ => "No measurable change. The fix did not help; consider reverting it.",
        };
        return new(verdict, changes, summary);
    }
}
