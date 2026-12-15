namespace Tracewright.Core.Model;

public enum FindingKind { Cause, Contributing, RuledOut }
public record EvidenceItem(string Metric, double Value, double Threshold, string Source);
public record Finding(string RuleId, string Title, FindingKind Kind, int Confidence, IReadOnlyList<EvidenceItem> Evidence);
