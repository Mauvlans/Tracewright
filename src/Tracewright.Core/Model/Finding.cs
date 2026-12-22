namespace Tracewright.Core.Model;

public enum FindingKind { Cause, Contributing, RuledOut }
public record EvidenceItem(string Metric, double Value, double Threshold, string Source);
/// <param name="Subject">The driver/device a finding names, so a more specific rule about the same subject wins.</param>
public record Finding(string RuleId, string Title, FindingKind Kind, int Confidence, IReadOnlyList<EvidenceItem> Evidence, string? Subject = null);
